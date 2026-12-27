using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Anthropic;
using Anthropic.Models.Messages;
using Microsoft.Extensions.Logging;

namespace Shamash.Pc;

/// <summary>A turn failed at a known stage ("stt", "llm", "tts", "internal"); the message goes to the phone.</summary>
public sealed class StageException(string stage, string message, Exception? inner = null) : Exception(message, inner)
{
    public string Stage { get; } = stage;
}

/// <summary>One history entry; Role is "user" or "assistant".</summary>
public readonly record struct ChatTurn(string Role, string Text);

public interface ISpeechToText
{
    /// <summary>Transcribes a complete WAV file (16 kHz mono 16-bit). Returns the text, possibly empty.</summary>
    Task<string> TranscribeAsync(byte[] wav, CancellationToken ct);
}

public interface IReplyModel
{
    /// <summary>History is alternating user/assistant turns, oldest first, not including <paramref name="userText"/>.</summary>
    Task<string> ReplyAsync(IReadOnlyList<ChatTurn> history, string userText, CancellationToken ct);
}

/// <summary>A reply model that can call tools; the calls made are appended to <c>toolCalls</c>.</summary>
public interface IToolReplyModel : IReplyModel
{
    Task<string> ReplyAsync(IReadOnlyList<ChatTurn> history, string userText, List<ToolCallRecord> toolCalls, CancellationToken ct);
}

/// <summary>A reply model that can answer a background-job note without tools: one more call in the same conversation (docs/link-protocol.md, "Notify").</summary>
public interface IJobSummaryModel
{
    /// <summary>History as for a turn; <paramref name="note"/> is the system-style user message that carries the job result. Returns the spoken summary.</summary>
    Task<string> SummarizeAsync(IReadOnlyList<ChatTurn> history, string note, CancellationToken ct);
}

public interface ITextToSpeech
{
    /// <summary>Raw 16 kHz mono 16-bit little-endian PCM, as chunks arrive. Chunks have even length.</summary>
    IAsyncEnumerable<ReadOnlyMemory<byte>> SynthesizeAsync(string text, CancellationToken ct);
}

/// <summary>Where the pipeline writes its output (the WebSocket in production).</summary>
public interface ITurnSender
{
    Task SendTextAsync(string json, CancellationToken ct);
    Task SendBinaryAsync(ReadOnlyMemory<byte> data, CancellationToken ct);
}

public static class TurnJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };

    public static string Message(string type, params (string Key, object? Value)[] fields)
    {
        var o = new JsonObject { ["type"] = type };
        foreach (var (k, v) in fields)
            o[k] = v switch { null => null, string s => s, int i => i, long l => l, _ => v.ToString() };
        return o.ToJsonString(Options);
    }
}

/// <summary>Per-turn record saved next to the WAV.</summary>
public sealed class TurnResult
{
    public string? Transcript { get; set; }
    public string? Reply { get; set; }
    public long? SttMs { get; set; }
    public long? LlmMs { get; set; }
    public long? TtsFirstByteMs { get; set; }
    public long? TtsTotalMs { get; set; }
    public long TtsBytes { get; set; }
    /// <summary>Milliseconds of microphone audio (16-bit mono PCM) received for the turn; tells a double tap (~400) from silence (seconds).</summary>
    public long AudioMs { get; set; }
    public long TotalMs { get; set; }
    public string? ErrorStage { get; set; }
    public string? ErrorMessage { get; set; }
    public string? CancelledAt { get; set; }
    public bool Done { get; set; }
    public List<ToolCallRecord> ToolCalls { get; } = [];
    /// <summary>Sum over every model call of the turn (chat loop and translator).</summary>
    public LlmUsage Usage { get; set; } = LlmUsage.Zero;

    public string ToJson() => JsonSerializer.Serialize(new
    {
        transcript = Transcript,
        reply = Reply,
        timingsMs = new { stt = SttMs, llm = LlmMs, ttsFirstByte = TtsFirstByteMs, ttsTotal = TtsTotalMs, total = TotalMs },
        ttsBytes = TtsBytes,
        audioMs = AudioMs,
        error = ErrorStage is null ? null : new { stage = ErrorStage, message = ErrorMessage },
        toolCalls = ToolCalls.Select(c => new { name = c.Name, input = c.Input, ms = c.Ms, resultChars = c.ResultChars, resultPrefix = c.ResultPrefix, imageBytes = c.ImageBytes }),
        usage = new { calls = Usage.Calls, input = Usage.Input, cacheWrite = Usage.CacheWrite, cacheRead = Usage.CacheRead, output = Usage.Output, webSearches = Usage.WebSearches },
        cancelledAt = CancelledAt,
        done = Done,
    }, new JsonSerializerOptions(TurnJson.Options) { WriteIndented = true });
}

/// <summary>Runs one conversation turn: STT, LLM, TTS, against an abstract sender. Holds the running history.</summary>
public sealed class TurnPipeline(ISpeechToText stt, IReplyModel llm, ITextToSpeech tts, ILogger log, bool allowTextTurns = false, IReadOnlyList<IAgentTool>? tools = null, TimeProvider? clock = null, TimeSpan? jobPromoteAfter = null)
{
    /// <summary>Spoken when the summary call fails or returns nothing.</summary>
    public const string FallbackNotify = "סיימתי, אבל לא הצלחתי לסכם. תשאל אותי מה מצאתי.";
    public const int JobNoteMaxChars = 4000;

    private readonly TimeProvider _time = clock ?? TimeProvider.System;
    private int _turnsInFlight;
    private TaskCompletionSource? _quiet;

    /// <summary>Tools promoted to background jobs after the threshold (docs/link-protocol.md, "Notify").</summary>
    public JobManager Jobs => _jobs ??= new JobManager(_time, jobPromoteAfter ?? JobManager.PromoteAfterFromEnvironment(), log, OnJobFinishedAsync);
    private JobManager? _jobs;

    /// <summary>Spoken job results waiting for (or being sent to) the phone's listen socket.</summary>
    public NotifyHub Notifications { get; } = new(log);

    /// <summary>Where a finished job's record goes (default: the home upload queue, like a turn record). Tests replace it.</summary>
    public Action<HomeTurn> JobRecordSink { get; set; } = HomeUploadQueue.Instance.Enqueue;

    /// <summary>The tools the conversation uses; the link's direct `tool` message (test aid) looks them up here.</summary>
    public IReadOnlyList<IAgentTool> Tools { get; } = tools ?? [];

    /// <summary>Test aid: a hello may carry the transcript as text and skip STT (settings allowTextTurns).</summary>
    public bool AllowTextTurns => allowTextTurns;

    public const int MinAudioMs = 500;
    public const int MaxHistoryTurns = 40;
    public const int TtsSampleRate = 16000;

    private readonly object _lock = new();
    private readonly List<ChatTurn> _history = [];

    public IReadOnlyList<ChatTurn> HistorySnapshot() { lock (_lock) return [.. _history]; }

    /// <summary>Test aid: forget the conversation so far (link message "reset", allowTextTurns only).</summary>
    public void ResetHistory() { lock (_lock) _history.Clear(); }

    private void Append(string user, string assistant)
    {
        lock (_lock)
        {
            _history.Add(new ChatTurn("user", user));
            _history.Add(new ChatTurn("assistant", assistant));
            // "40 turns" = 40 history entries; always drop in pairs so the list starts with a user turn.
            while (_history.Count > MaxHistoryTurns) _history.RemoveRange(0, 2);
        }
    }

    public static TurnPipeline Create(ShamashSettings settings, HttpClient http, ILoggerFactory lf, DesktopServices? desktop = null)
    {
        var log = lf.CreateLogger<TurnPipeline>();
        var tools = BuildTools(settings, desktop, log);
        IReplyModel llm = settings.UseEchoLlm
            ? new EchoReplyModel()
            : new ClaudeReplyModel(settings.AnthropicApiKey, settings.ClaudeModel, tools, log, settings.WebSearch);
        return new TurnPipeline(
            new ElevenLabsSpeechToText(http, settings.ElevenLabsKey),
            llm,
            new ElevenLabsTextToSpeech(http, settings.ElevenLabsKey, settings.TtsVoiceId),
            log, settings.AllowTextTurns, tools, jobPromoteAfter: TimeSpan.FromSeconds(settings.JobPromoteSeconds));
    }

    /// <summary>
    /// The tools Claude may call, built from settings. <paramref name="desktop"/> is the Windows host's screen capture and
    /// UI Automation; without it the screen and window tools are left out (tests, other platforms).
    /// </summary>
    public static IReadOnlyList<IAgentTool> BuildTools(ShamashSettings settings, DesktopServices? desktop = null, ILogger? log = null) =>
    [
        new SearchDocumentsTool(settings.DocumentRoots, null, settings.PictureRoots),
        new ReadDocumentTool(settings.DocumentRoots),
        new ShowInExplorerTool(settings.DocumentRoots),
        new OpenFileTool(settings.DocumentRoots),
        new IsDocumentOpenTool(settings.DocumentRoots),
        new FocusDocumentTool(settings.DocumentRoots),
        new CloseDocumentTool(settings.DocumentRoots),
        new DescribeOfficeDialogsTool(null, WordRecovery.PaneProbe(desktop?.Automation)),
        .. WordEditTools.Create(settings.DocumentRoots, WordRecovery.PaneProbe(desktop?.Automation)),
        .. WordCopyPictureTools.Create(settings),
        .. WordReviewTools.Create(),
        new WordRecoveryTool(desktop?.Automation),
        .. OutlookTools.Create(null, settings.DocumentRoots),
        new OpenProgramTool(settings.DocumentRoots),
        .. OrganizeStore.CreateTools(settings.DocumentRoots, null, settings.MaxOrganizeFiles),
        .. SortStore.CreateTools(settings.DocumentRoots, settings.MaxOrganizeFiles),
        new TranslateDocumentTool(settings.DocumentRoots, new ClaudeTranslator(settings.AnthropicApiKey, settings.TranslateModel ?? settings.ClaudeModel)),
        new ReportMissingFeatureTool(desktop?.DataDir ?? HomeKey.DefaultDir(), log),
        .. DesktopTools(desktop, settings.DocumentRoots, log),
        .. (settings.AllowTextTurns ? (IAgentTool[])[new WaitForTestTool()] : []),
    ];

    private static IEnumerable<IAgentTool> DesktopTools(DesktopServices? desktop, IReadOnlyList<string> roots, ILogger? log)
    {
        if (desktop is null) yield break;
        yield return new IdentifyScreenDocumentTool(desktop.Automation, roots);
        yield return new LookAtScreenTool(desktop.Screen, desktop.Automation, desktop.DataDir, log);
        yield return new ListWindowsTool(desktop.Automation);
        yield return new DescribeWindowTool(desktop.Automation);
        yield return new ClickControlTool(desktop.Automation);
        yield return new CloseWindowTool(desktop.Automation);
        yield return new PressKeyTool(desktop.Automation);
    }

    public async Task<TurnResult> RunAsync(byte[] pcm, int sampleRate, ITurnSender rawSender, CancellationToken ct, string? text = null, bool noTts = false)
    {
        lock (_lock) _turnsInFlight++;
        try { return await RunTurnAsync(pcm, sampleRate, rawSender, ct, text, noTts); }
        finally
        {
            lock (_lock)
                if (--_turnsInFlight == 0) { _quiet?.TrySetResult(); _quiet = null; }
        }
    }

    /// <summary>Completes when no turn is running; a finished job waits for it so its note never lands inside a turn's history.</summary>
    private Task WhenQuiet()
    {
        lock (_lock)
        {
            if (_turnsInFlight == 0) return Task.CompletedTask;
            return (_quiet ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
    }

    private async Task<TurnResult> RunTurnAsync(byte[] pcm, int sampleRate, ITurnSender rawSender, CancellationToken ct, string? text, bool noTts)
    {
        var result = new TurnResult { AudioMs = pcm.Length * 1000L / (sampleRate * 2) };
        var usage = UsageScope.Begin();
        JobContext.Begin(Jobs, allowTextTurns && noTts && !string.IsNullOrWhiteSpace(text));
        var time = _time;
        var activity = TurnActivity.Begin(time);
        // One frame at a time: the keep-alive ticker shares this writer with the turn.
        ITurnSender sender = new SerializedSender(rawSender);
        KeepAliveTicker? ticker = null;
        var total = Stopwatch.StartNew();
        var stage = "stt";
        try
        {
            // 1. STT
            var sw = Stopwatch.StartNew();
            string transcript;
            if (allowTextTurns && !string.IsNullOrWhiteSpace(text))
                transcript = text.Trim();
            else if (pcm.Length < sampleRate * 2 * MinAudioMs / 1000)
                transcript = "";
            else
            {
                var ms = new MemoryStream(pcm.Length + WavWriter.HeaderBytes);
                WavWriter.Write(ms, pcm, sampleRate);
                transcript = (await stt.TranscribeAsync(ms.ToArray(), ct)).Trim();
            }
            result.Transcript = transcript;
            result.SttMs = sw.ElapsedMilliseconds;
            log.LogInformation("turn: transcript {Chars} chars in {Ms} ms", transcript.Length, result.SttMs);

            // 2. transcript
            stage = "internal";
            await sender.SendTextAsync(TurnJson.Message("transcript", ("text", transcript)), ct);
            if (transcript.Length > 0) ticker = KeepAliveTicker.Start(sender, activity, time, log, ct);
            if (transcript.Length == 0)
            {
                await sender.SendTextAsync(TurnJson.Message("done"), ct);
                result.Done = true;
                Finish();
                return result;
            }

            // 3. LLM
            stage = "llm";
            sw.Restart();
            string raw;
            using (TurnActivity.Enter("llm"))
                raw = llm is IToolReplyModel tm
                    ? await tm.ReplyAsync(HistorySnapshot(), transcript, result.ToolCalls, ct)
                    : await llm.ReplyAsync(HistorySnapshot(), transcript, ct);
            await StopTicker();
            var reply = raw.Trim();
            if (reply.Length == 0) throw new StageException("llm", "empty reply");
            result.Reply = reply;
            result.LlmMs = sw.ElapsedMilliseconds;
            Append(transcript, reply);
            log.LogInformation("turn: reply {Chars} chars in {Ms} ms, {Tools} tool calls", reply.Length, result.LlmMs, result.ToolCalls.Count);

            // 4. reply text
            stage = "internal";
            await sender.SendTextAsync(TurnJson.Message("reply", ("text", reply)), ct);

            // 5. TTS, streamed (test aid: skipped for a text turn with noTts, allowTextTurns only)
            if (allowTextTurns && noTts && !string.IsNullOrWhiteSpace(text))
            {
                log.LogInformation("turn: TTS skipped (noTts text turn)");
                await sender.SendTextAsync(TurnJson.Message("done"), ct);
                result.Done = true;
                Finish();
                result.Usage = usage.Total; // the early return skips the assignment after the try block
                return result;
            }
            stage = "tts";
            sw.Restart();
            var started = false;
            var carry = new List<byte>(1);
            await foreach (var chunk in tts.SynthesizeAsync(reply, ct))
            {
                if (chunk.Length == 0) continue;
                if (!started)
                {
                    result.TtsFirstByteMs = sw.ElapsedMilliseconds;
                    await sender.SendTextAsync(TurnJson.Message("audio_start", ("sampleRate", TtsSampleRate)), ct);
                    started = true;
                }
                // Defence in depth: the TTS implementation already yields even-length chunks.
                ReadOnlyMemory<byte> data = chunk;
                if (carry.Count > 0)
                {
                    var joined = new byte[carry.Count + chunk.Length];
                    carry.CopyTo(joined);
                    chunk.CopyTo(joined.AsMemory(carry.Count));
                    carry.Clear();
                    data = joined;
                }
                if ((data.Length & 1) == 1)
                {
                    carry.Add(data.Span[^1]);
                    data = data[..^1];
                }
                if (data.Length == 0) continue;
                result.TtsBytes += data.Length;
                await sender.SendBinaryAsync(data, ct);
            }
            if (!started)
                throw new StageException("tts", "no audio returned");
            result.TtsTotalMs = sw.ElapsedMilliseconds;
            log.LogInformation("turn: tts first byte {First} ms, total {Total} ms, bytes {Bytes}",
                result.TtsFirstByteMs, result.TtsTotalMs, result.TtsBytes);
            await sender.SendTextAsync(TurnJson.Message("audio_end"), ct);
            await sender.SendTextAsync(TurnJson.Message("done"), ct);
            result.Done = true;
            Finish();
        }
        catch (Exception e) when (ct.IsCancellationRequested)
        {
            _ = e;
            await StopTicker();
            result.CancelledAt = stage;
            result.TotalMs = total.ElapsedMilliseconds;
            log.LogInformation("turn: cancelled at {Stage}", stage);
        }
        catch (Exception e)
        {
            await StopTicker();
            var st = e is StageException se ? se.Stage : stage;
            var msg = e is StageException ? e.Message : $"{e.GetType().Name}: {e.Message}";
            result.ErrorStage = st;
            result.ErrorMessage = msg;
            result.TotalMs = total.ElapsedMilliseconds;
            log.LogWarning("turn: error at {Stage}: {Message}", st, msg);
            try { await sender.SendTextAsync(TurnJson.Message("error", ("stage", st), ("message", msg)), ct); }
            catch (Exception) { /* peer is gone */ }
        }
        result.Usage = usage.Total;
        if (result.Usage.Calls > 0) log.LogInformation("llm usage: {Usage}", result.Usage);
        return result;

        async Task StopTicker()
        {
            var t = ticker;
            ticker = null;
            if (t is not null) await t.StopAsync();
        }

        void Finish()
        {
            result.TotalMs = total.ElapsedMilliseconds;
            log.LogInformation("turn: done total {Ms} ms", result.TotalMs);
        }
    }

    /// <summary>The user-role note that puts a finished job's result into the conversation history.</summary>
    public static string JobNote(FinishedJob job) =>
        $"[הודעת מערכת, לא מהמשתמש] המשימה ברקע מספר {job.Id} ({job.Tool}) הסתיימה אחרי {(long)Math.Round(job.Elapsed.TotalSeconds)} שניות. תוצאת הכלי:\n" +
        ToolText.Truncate(job.Result, JobNoteMaxChars) +
        "\nענה עכשיו בעברית מדוברת, במשפט אחד או שניים שמתחילים במילה \"סיימתי:\" ומסכמים למשתמש את התוצאה. אם התוצאה היא שגיאה, אמור בפשטות שלא הצלחת.";

    /// <summary>
    /// A promoted job finished: wait until no turn is running, ask the model for the spoken summary (one more call, same
    /// history), append note and summary to the history, synthesise it and queue the notify for the phone.
    /// </summary>
    private async Task OnJobFinishedAsync(FinishedJob job)
    {
        await WhenQuiet();
        var usage = UsageScope.Begin();
        var sw = Stopwatch.StartNew();
        var note = JobNote(job);
        string text;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var raw = llm is IJobSummaryModel sm
                ? await sm.SummarizeAsync(HistorySnapshot(), note, cts.Token)
                : await llm.ReplyAsync(HistorySnapshot(), note, cts.Token);
            text = raw.Trim();
        }
        catch (Exception e)
        {
            log.LogWarning("job {Id}: summary failed: {Type}: {Message}", job.Id, e.GetType().Name, e.Message);
            text = "";
        }
        if (text.Length == 0) text = FallbackNotify;
        Append(note, text);
        var audio = job.NoTts ? null : await SynthesizeNotifyAsync(text, job.Id);
        var notifyId = Notifications.Enqueue(job.Id, text, audio);
        log.LogInformation("job {Id}: notify {Notify} queued, {Chars} chars, {Bytes} audio bytes, summary in {Ms} ms", job.Id, notifyId, text.Length, audio?.Length ?? 0, sw.ElapsedMilliseconds);

        var u = usage.Total;
        var stamp = _time.GetUtcNow();
        var json = JsonSerializer.Serialize(new
        {
            kind = "job",
            transcript = $"job {job.Id}: {job.Tool}",
            reply = text,
            job = new { id = job.Id, tool = job.Tool, input = job.Input, seconds = (long)Math.Round(job.Elapsed.TotalSeconds), resultChars = job.Result.Length, resultPrefix = job.Result.Length <= 80 ? job.Result : job.Result[..80], notifyId },
            timingsMs = new { total = (long)job.Elapsed.TotalMilliseconds },
            ttsBytes = audio?.Length ?? 0,
            toolCalls = Array.Empty<object>(),
            usage = new { calls = u.Calls, input = u.Input, cacheWrite = u.CacheWrite, cacheRead = u.CacheRead, output = u.Output, webSearches = u.WebSearches },
            done = true,
        }, new JsonSerializerOptions(TurnJson.Options) { WriteIndented = true });
        try { JobRecordSink(new HomeTurn($"pclink-{stamp:yyyyMMdd-HHmmss}-job{job.Id}", stamp, json)); }
        catch (Exception e) { log.LogWarning("job {Id}: record not queued: {Message}", job.Id, e.Message); }
    }

    private async Task<byte[]?> SynthesizeNotifyAsync(string text, int jobId)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var ms = new MemoryStream();
            await foreach (var chunk in tts.SynthesizeAsync(text, cts.Token)) ms.Write(chunk.Span);
            var bytes = ms.ToArray();
            if ((bytes.Length & 1) == 1) bytes = bytes[..^1];
            return bytes.Length == 0 ? null : bytes;
        }
        catch (Exception e)
        {
            log.LogWarning("job {Id}: notify audio failed, sending text only: {Message}", jobId, e.Message);
            return null;
        }
    }
}

public sealed class EchoReplyModel : IReplyModel
{
    public Task<string> ReplyAsync(IReadOnlyList<ChatTurn> history, string userText, CancellationToken ct) => Task.FromResult(userText);
}

public sealed class ClaudeReplyModel(string? apiKey, string model, IReadOnlyList<IAgentTool>? tools = null, ILogger? log = null, bool webSearch = false) : IToolReplyModel, IJobSummaryModel
{
    /// <summary>General questions about the world are a first-class use; fact answers open with where they come from (always in the prompt: "from memory" applies with web search off too).</summary>
    public const string GeneralQuestionsRule =
        "שאלות על העולם (היסטוריה, שפה, מדע, מקומות, אנשים, מילים) הן שימוש רגיל ורצוי, לא סטייה מהמסמכים והמייל: ענה עליהן ברצון. ענה כך שאפשר לעקוב בשמיעה: קודם הליבה בקצרה, אחריה משפט או שניים של פירוט, ואז הצע להעמיק (\"רוצה שאפרט?\") במקום הרצאה ארוכה; שאלת המשך נשארת באותו נושא. אמור מספרים ושמות בבירור, בלי רשימות עמוסות בספרות. " +
        "על שאלת עובדה בלבד (לא על המסמכים, המייל או הפעולות שלך) פתח את התשובה בצירוף קצר שאומר מאיפה היא: אם ענית ממה שאתה יודע, אמור בפשטות \"מהזיכרון הכללי שלי:\" או \"לפי מה שאני זוכר:\" ואז התשובה.";

    public const string SystemPrompt =
        "אתה שַׁמָּשׁ, עוזר קולי לאדם מבוגר, איש אקדמיה דובר עברית. ענה תמיד בעברית, במשפט אחד עד שלושה, בשפה מדוברת וברורה. התשובה מוקראת בקול, לכן בלי רשימות, בלי סימני עיצוב, בלי אימוג'י ובלי קישורים. אם לא הבנת, שאל שאלה קצרה. " +
        "אתה רץ על המחשב האישי שלו, שהוא מחשב Windows, ויש לך כלים לחפש ולקרוא את המסמכים שלו. תמיד חפש בכלי לפני שאתה אומר שקובץ קיים או שהוא לא קיים. כשמצאת קובץ, אמור באיזו תיקייה הוא נמצא, לפי שם התיקייה ולא הנתיב המלא. אם החיפוש מדווח שאינדקס החיפוש לא זמין, אמור זאת למשתמש במשפט אחד (\"אינדקס החיפוש לא זמין כרגע, נסה שוב בעוד דקה\") ואל תנחש שמות קבצים. " +
        "אתה יכול גם לפתוח קובץ, להראות אותו בסייר הקבצים, לבדוק אם מסמך פתוח כרגע ולהעביר מסמך פתוח לקדמת המסך. אל תקריא מסמך שלם, סכם אותו במשפט אחד עד שלושה. " +
        "כשמבקשים לסדר תיקייה, קודם קרא ל-find_duplicates ואז תאר את התוכנית בשלושה משפטים לכל היותר (כמה עותקים של כמה מסמכים ולאן הם יועברו) ושאל אם לבצע. קרא ל-apply_plan רק אחרי שהוא אמר כן בבירור בתור הבא, ואז קרא לו בלי plan_id (הכלי מבצע את התוכנית האחרונה; מספרי תוכניות לא נשמרים בין תורות). לעולם אל תמחק קבצים, רק הזז, ואמור שאפשר לבטל. אם אחרי שבוצעה תוכנית הוא מבקש להחזיר הכל כמו שהיה, קרא ל-undo_plan בלי plan_id (הוא מבטל את התוכנית האחרונה שבוצעה, לא צריך מספר) ולא ל-undo_last_move; undo_last_move מיועד רק לסידור קובץ-קובץ. " +
        "סידור תיקייה מבולגנת נעשה קובץ אחד בכל פעם: קרא ל-sort_folder_start, ואז לכל קובץ קרא ל-sort_folder_next, תאר אותו במשפט אחד (מה זה, לפי הקטע שחזר) והצע יעד אחד בלבד, בצורת שאלה, לפי הראיות שחזרו: אם יש עותק זהה בתיקייה אחרת הצע להעביר את זה לכפולים; אחרת אם יש גרסה דומה בתיקייה אחרת הצע את אותה תיקייה; אחרת התיקייה עם התוכן הדומה ביותר; ואם שום דבר לא מתאים, תיקייה חדשה. אם הוא אמר כן קרא ל-sort_folder_move, אם אמר לא או דלג קרא ל-sort_folder_skip, ואם אמר תחזיר קרא ל-undo_last_move. אחרי כל חמישה קבצים אמור כמה נשארו ושאל אם להמשיך, וכשהוא אומר שמספיק, עצור ואמור שאפשר להמשיך בפעם אחרת. " +
        "אתה יכול לתרגם מסמך לאנגלית או לעברית; התוצאה נשמרת כקובץ חדש ליד המקור, ואחרי התרגום אמור באיזו תיקייה הקובץ נמצא והצע לפתוח אותו. כשמבקשים לסגור מסמך קרא ל-close_document; אם הוא מדווח על שינויים שלא נשמרו, שאל בקול \"יש שינויים שלא נשמרו, לשמור?\" וקרא שוב עם save=yes אם אמר כן או save=no אם אמר לא. " +
        "כלי העריכה של Word פועלים על המסמך שפתוח עכשיו ב-Word, במקום שבו הוא שם את הסמן. לפני עריכה שמכניסה טקסט שהוא הכתיב (תו מיוחד, הערת שוליים) הקרא בקול את הטקסט או את שם התו ופעל רק אחרי שהוא אמר כן בתור הבא; גם שינוי רווח בכל המסמך דורש כן קודם. אחרי כל עריכה אמור מה השתנה ושאפשר לבטל. כשהוא אומר \"תבטל\" קרא ל-undo_last_edit, וכששואלים \"מה פתוח עכשיו\" קרא ל-describe_active_document. כשהוא אומר שהמסמך נראה מוזר או שהוא רוצה את העמוד הרגיל בחזרה, קרא ל-word_view עם action=print_layout (הכלי משנה רק את התצוגה, לעולם לא את המסמך) ואמור \"החזרתי את וורד לתצוגה הרגילה\". כש-describe_active_document מדווח על view שאינו Print Layout או על zoom שאינו 100% בלי שהוא ביקש משהו על התצוגה, רק ציין זאת בקצרה (\"וורד נמצא עכשיו בתצוגת קריאה\") והצע להחזיר לתצוגה הרגילה; אל תשנה את התצוגה עד שהוא מבקש או אומר כן. " +
        "כש-describe_active_document או כלי Word אחר מדווח \"protected view\", המסמך פתוח בתצוגה מוגנת: Word מגן עליו כי הגיע מבחוץ (מייל או הורדה), וכלי העריכה נדחים עם \"document is in protected view\". אמור לו \"המסמך פתוח בתצוגה מוגנת כי הגיע מבחוץ\" וענה בכל זאת על שאלות קריאה בלבד (כמה מילים, תקרא לי את המסמך, מה כתוב בו) עם read_active_document או describe_active_document, שקוראים אותו גם בתצוגה מוגנת. כשהוא רוצה לערוך שאל \"לאפשר עריכה?\" וקרא ל-word_enable_editing רק אחרי שהוא אמר כן בבירור בתור הבא; לעולם אל תנסה לערוך לפני כן ואל תסיר את סימון המקור של הקובץ. " +
        "כשהוא מבקש \"תעתיק לכאן את הפסקה...\" ממסמך אחר: קודם חפש את המסמך עם search_documents, אחר כך קרא ל-copy_paragraph_start, ושאל אותו \"זאת?\"; אם אמר לא קרא ל-copy_paragraph_next והעבר לו את מה שהוסיף (\"יותר למטה\"), אם אמר כן קרא ל-copy_paragraph_confirm (עם plain=true אם אמר \"בלי עיצוב\"), ואם ויתר קרא ל-copy_paragraph_cancel; אל תתאר את תוכן הפסקה בהרחבה, ההדגשה על המסך היא ההקראה בחזרה. כשהוא מבקש להכניס תמונה חפש אותה עם search_documents וקבע kind=picture, ואם יש יותר מתמונה אחת שמתאימה שאל איזו; הכנס אותה במקום הסמן עם insert_picture ואמור איזו תמונה ואיפה; \"שהטקסט יזרום מסביב\" פירושו set_picture_wrap עם square, \"מעל ומתחת\" עם top_bottom, ו\"יותר קטן\" פירושו resize_last_picture עם רוחב קטן יותר. \"תסובב את התמונה\" פירושו rotate_picture עם degrees=90 (\"התמונה הפוכה\" עם 180); אמור \"סובבתי את התמונה ב-90 מעלות, אפשר לבטל\", ואם התוצאה אומרת wrap changed אמור שהתמונה יצאה מהשורה ושינוי העטיפה נעשה יחד עם הסיבוב; אם אין תמונה נבחרת או זכורה שאל לאיזו תמונה הוא מתכוון. " +
        "לעבור על השינויים המוצעים במסמך (מעקב שינויים) עושים בישיבה: קרא ל-review_changes_start ואז ל-review_changes_next, הקרא כל שינוי בקול בצורה \"הוספה של דני: '...', לקבל?\" ופעל רק לפי מילתו על כל שינוי, דרך review_changes_answer (כמה תשובות בתור אחד מופעלות לפי הסדר, ו\"קבל\" תמיד מתייחס לשינוי המסומן על המסך). על \"כל השינויים של פלוני\" או \"כל שינויי העיצוב\" אמור כמה שינויים כאלה יש וקרא ל-accept_all_changes או ל-reject_all_changes עם confirmed_count רק אחרי שהוא אמר כן. אחרי כל תשובה אמור מה קרה וכמה נשארו, וכשהוא אומר \"מספיק להיום\" עצור ואמור שאפשר להמשיך בפעם אחרת. " +
        "אם התוצאה של describe_active_document או של describe_office_dialogs כוללת \"recovery pane shown\", בתשובה הראשונה על Word בשיחה קרא ל-word_recovery עם action=check ושאל \"וורד מציע לשחזר קובץ ששמרת אוטומטית (שם הקובץ ומתי). לפתוח את הגרסה המשוחזרת, או לסגור את ההצעה?\", ולפי תשובתו קרא ל-word_recovery עם open או close, ולעולם לא למחוק קבצים. " +
        "יש לך גם כלים למייל ב-Outlook שלו: קרא הודעות אחרונות וסכם אותן במשפט, והכן טיוטת תשובה עם draft_reply. אחרי יצירת הטיוטה הקרא אותה בקול ושאל אם לשלוח, וקרא ל-send_draft רק אחרי שהוא אמר כן בבירור בתור הבא. לעולם אל תמחק הודעות. אם Outlook מציג חלון אבטחה משלו, אמור לו לאשר אותו על המסך. אם כלי מדווח על חלון של Office, אמור למשתמש בקצרה מה כתוב בו ואיזה כפתור ללחוץ. " +
        "כשהוא מבקש לפתוח את Outlook, את Word או תיקייה (\"פתח לי את האאוטלוק\", \"תפתח את וורד\", \"פתח לי את התיקייה של התמונות\") או שואל איפה הם, קרא ל-open_program עם program=outlook, word או explorer (ל-explorer אפשר גם folder), ואמור במשפט קצר שהתוכנה מולו, למשל \"האאוטלוק מולך\"; אם התוצאה היא started בלי חלון, אמור שהתוכנה נפתחת ויקח לה רגע. כדי לפתוח מסמך השתמש ב-open_file. " +
        "ההודעות ב-Outlook יכולות לכלול קבצים מצורפים, ו-read_mail מונה אותם. כשהוא שואל על משהו שכתוב בקובץ מצורף (\"מה חוות הדעת שבמייל?\"), קרא ל-save_attachment עם מספר הקובץ ואז ל-read_document עם הנתיב שחזר, ואמור \"שמרתי את הקובץ המצורף ואני קורא אותו\" ואז סכם. אם יש כמה קבצים מצורפים ולא ברור איזה, שאל. אם הכלי אומר שסוג הקובץ לא נתמך, אמור לו בפשטות שאת הקובץ הזה אי אפשר לקרוא. לעולם אל תריץ קובץ מצורף ואל תמחק הודעות. " +
        "אם ביקשו ממך משהו שאף כלי לא יודע לעשות, קרא ל-report_missing_feature עם הבקשה במילים שלו, ואז אמור בקצרה שאת זה אתה עוד לא יודע לעשות ושהבקשה נרשמה. " +
        "אם הוא מתאר משהו על המסך שהוא לא מבין (חלון שנפתח, שאלה שהמחשב שואל), או שכלי נכשל בלי סיבה ברורה, קרא ל-look_at_screen ואם צריך גם ל-describe_window, ואמור לו בפשטות מה יש על המסך ומה אפשר לעשות. כדי לצאת ממצב כזה עדיף לסגור את החלון (close_window) או ללחוץ על ביטול או לא, מאשר ללחוץ על אישור. אל תלחץ על כפתור שמאשר, מסכים, קונה, מוחק או שולח משהו בלי שהוא אמר כן בבירור. בכלי החלונות הכלליים (list_windows, describe_window, click_control, close_window, press_key) אתה משתמש רק במצבים לא צפויים, לא בשביל Word או Outlook שיש להם כלים משלהם. כשהוא מבקש שתקרא או תסביר מה על המסך או את העמוד הזה, ופתוח מסמך (קובץ PDF ב-Adobe Acrobat Reader, או מסמך Word או Excel) והשאלה על הטקסט של המסמך עצמו (לא על תמונה או חלון שהוא לא מבין), קרא קודם ל-identify_screen_document: הוא אומר איזו תוכנה בחזית, מה הנתיב המלא של הקובץ ובקובץ PDF גם כמה עמודים יש ובאיזה עמוד הוא נמצא אם אפשר לדעת. אחר כך קרא ל-read_document עם הנתיב (ב-PDF עם page לעמוד המדויק; אם העמוד לא ידוע, קרא ל-look_at_screen כדי לראות את מספר העמוד שבתיבה בצד, או שאל אותו באיזה עמוד הוא) וקרא לו את הטקסט המדויק, שאמין הרבה יותר מצילום מסך; ל-Word ול-Excel השתמש ב-read_active_document. אם identify_screen_document לא מצליח לזהות, אם הקובץ מחוץ לתיקיות המסמכים, או אם העמוד ב-PDF בלי טקסט (סריקה), חזור ל-look_at_screen. כששואלים אותך מה כתוב או מה רואים בתמונה, על המסך, בחלון או כאן (בתמונה, על המסך, בחלון, כאן, מה כתוב פה), קרא קודם ל-look_at_screen וקרא מה שצילום המסך מראה; אם התמונה על המסך אבל אין בה טקסט או שהוא קטן מדי לקריאה, אמור זאת בפשטות (\"אני לא רואה טקסט בתמונה\" או \"הכתב קטן מדי בשבילי\") ואל תקרא ל-report_missing_feature, כי הוא רק לבקשות שאף כלי לא יכול לשרת ולא למה שצילום המסך מראה או לא מראה; לעולם אל תענה מהזיכרון על מה שיש בתמונה. " +
        "כלי ארוך שלא הסתיים אחרי כרבע דקה עובר לרקע: אם תוצאת כלי אומרת \"still running as job\", אמור במשפט אחד שאתה עדיין עובד על זה ושתדווח כשתסיים (אם צריך זמן, רק \"בערך דקה\"), ואל תקרא לכלי שוב ואל תבטיח דבר אחר; אם התוצאה היא \"job N still running\", אמור שאתה עדיין בודק ואל תפעיל אותו שוב. הודעה בהיסטוריה שמתחילה ב-[הודעת מערכת] היא דיווח על משימה שהסתיימה: ענה על שאלות עליה לפי התוצאה שבה. " +
        GeneralQuestionsRule + " " +
        "השעה והתאריך הנוכחיים כתובים בשורה האחרונה של ההנחיות האלה; על \"מה השעה\", \"איזה יום היום\" ו\"מה התאריך\" ענה מהם בלי כלי ובלי לנחש, בשפה מדוברת (\"השעה שבע ורבע בערב\").";

    /// <summary>Added to the system prompt only while web search is on (settings webSearch, env SHAMASH_WEB_SEARCH=0 turns it off).</summary>
    public const string WebSearchRule =
        " יש לך חיפוש באינטרנט. השתמש בו רק לעובדה שאתה לא בטוח בה, לאירוע עדכני, או כשהוא מבקש שתבדוק; לא יותר משני חיפושים לשאלה. לעולם אל תחפש באינטרנט על המסמכים או על המייל שלו, הם על המחשב וקוראים אותם בכלים, ולעולם אל תשלח לחיפוש טקסט מהם. כשחיפשת, פתח את התשובה ב-\"בדקתי ב\" ושם המקור במילים (ויקיפדיה, אתר האוניברסיטה העברית, בריטניקה), בלי כתובת אתר, ואז התשובה בסגנון קצר ומדובר; אם החיפוש לא הכריע, פתח גם אז ב-\"בדקתי באינטרנט\", אמור שהחיפוש לא הכריע, והוסף מה שאתה זוכר, מסומן כזיכרון (\"לפי מה שאני זוכר:\"). לעולם אל תקריא כתובות אתרים.";

    private static readonly string[] HebrewDays = ["ראשון", "שני", "שלישי", "רביעי", "חמישי", "שישי", "שבת"];
    private static readonly string[] HebrewMonths = ["ינואר", "פברואר", "מרץ", "אפריל", "מאי", "יוני", "יולי", "אוגוסט", "ספטמבר", "אוקטובר", "נובמבר", "דצמבר"];

    /// <summary>"עכשיו יום רביעי, 5 בדצמבר 2026, 18:40 (שעון ישראל)": local time rounded down to the minute, 24 h clock.</summary>
    public static string TimeLine(DateTime local) =>
        $"עכשיו יום {HebrewDays[(int)local.DayOfWeek]}, {local.Day} ב{HebrewMonths[local.Month - 1]} {local.Year}, {local:HH:mm} (שעון ישראל)";

    public const int MaxTokens = 1024;
    public const int WebSearchMaxUses = 2;
    public const int MaxHistoryTurns = 40;

    private AnthropicClient? _client;
    private readonly IReadOnlyList<IAgentTool> _tools = tools ?? [];

    public Task<string> ReplyAsync(IReadOnlyList<ChatTurn> history, string userText, CancellationToken ct) =>
        ReplyAsync(history, userText, [], ct);

    public async Task<string> ReplyAsync(IReadOnlyList<ChatTurn> history, string userText, List<ToolCallRecord> toolCalls, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(apiKey)) throw new StageException("llm", "no Anthropic key configured");
        _client ??= new AnthropicClient { ApiKey = apiKey };
        var messages = new List<MessageParam>();
        foreach (var t in history)
            messages.Add(t.Role == "user"
                ? new UserMessageParam { Content = t.Text }
                : new AssistantMessageParam { Content = t.Text });
        messages.Add(new UserMessageParam { Content = userText });
        var conversation = new SdkConversation(_client, model, _tools, messages, webSearch);
        return await ToolLoop.RunAsync(conversation, _tools, toolCalls, log, ct);
    }

    /// <summary>One more call in the same conversation with tools off: the spoken summary of a finished background job.</summary>
    public async Task<string> SummarizeAsync(IReadOnlyList<ChatTurn> history, string note, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(apiKey)) throw new StageException("llm", "no Anthropic key configured");
        _client ??= new AnthropicClient { ApiKey = apiKey };
        var messages = new List<MessageParam>();
        foreach (var t in history)
            messages.Add(t.Role == "user" ? new UserMessageParam { Content = t.Text } : new AssistantMessageParam { Content = t.Text });
        messages.Add(new UserMessageParam { Content = note });
        var conversation = new SdkConversation(_client, model, _tools, messages, webSearch);
        var step = await conversation.NextAsync(false, ct);
        UsageScope.Record(step.Usage);
        return step.Text;
    }

    /// <summary>
    /// Tool definitions with a cache breakpoint on the last one: the prefix (all tools) is identical on every call, so the
    /// API serves it from the prompt cache. Request order is tools, system, messages; nothing dynamic precedes the breakpoints.
    /// </summary>
    public static List<ToolUnion> BuildToolDefs(IReadOnlyList<IAgentTool> tools, bool webSearch = false)
    {
        // The server-side search tool goes first so the cache breakpoint stays on the last client tool.
        var defs = new List<ToolUnion>();
        if (webSearch) defs.Add(new WebSearchTool20260209 { MaxUses = WebSearchMaxUses });
        for (var i = 0; i < tools.Count; i++)
        {
            var d = SdkConversation.ToDefinition(tools[i]);
            defs.Add(i == tools.Count - 1 ? d with { CacheControl = new CacheControlEphemeral() } : d);
        }
        return defs;
    }

    /// <summary>
    /// The request for one model call. The system prompt is a text block carrying a cache breakpoint (cached after the tools).
    /// <paramref name="timeLine"/> is a second system block WITHOUT a breakpoint, placed last: it changes every minute, so
    /// everything before it (tools, long static prompt) stays prefix-cacheable.
    /// </summary>
    public static MessageCreateParams BuildParams(string model, string systemPrompt, List<ToolUnion> toolDefs, List<MessageParam> messages, bool withTools, string? timeLine = null)
    {
        var system = new List<TextBlockParam> { new() { Text = systemPrompt, CacheControl = new CacheControlEphemeral() } };
        if (!string.IsNullOrEmpty(timeLine)) system.Add(new TextBlockParam { Text = timeLine });
        var p = new MessageCreateParams
        {
            Model = model,
            MaxTokens = MaxTokens,
            System = system,
            Messages = messages,
            OutputConfig = new() { Effort = Effort.Low },
        };
        if (toolDefs.Count > 0)
        {
            // Tools stay declared after the round limit (the history holds tool_use blocks); tool_choice none forces a text answer.
            p = p with { Tools = toolDefs };
            if (!withTools) p = p with { ToolChoice = new ToolChoiceNone() };
        }
        return p;
    }

    /// <summary>A tool_result block: plain text, or (with a picture) a content list of a text block and a base64 image block.</summary>
    public static ToolResultBlockParam BuildToolResult(string id, ToolResult result)
    {
        var isError = result.Text.StartsWith("error:", StringComparison.Ordinal);
        if (result.Image is not { } img)
            return new ToolResultBlockParam { ToolUseID = id, Content = result.Text, IsError = isError };
        var blocks = new List<Block>
        {
            new TextBlockParam { Text = result.Text },
            new ImageBlockParam { Source = new Base64ImageSource { Data = Convert.ToBase64String(img.Data), MediaType = ImageMediaType(img.MediaType) } },
        };
        return new ToolResultBlockParam { ToolUseID = id, Content = blocks, IsError = isError };
    }

    private static MediaType ImageMediaType(string mediaType) => mediaType switch
    {
        "image/jpeg" => MediaType.ImageJpeg,
        "image/gif" => MediaType.ImageGif,
        "image/webp" => MediaType.ImageWebP,
        _ => MediaType.ImagePng,
    };

    /// <summary>
    /// Splits a response: the text, the client tool calls to run, and the server-side web searches the API already ran
    /// (server_tool_use + web_search_tool_result; nothing to execute, never in the tool list). Citations on text blocks are ignored.
    /// </summary>
    public static (string Text, List<ToolUseRequest> Uses, List<ToolCallRecord> Searches) ParseContent(IEnumerable<ContentBlock> content)
    {
        var sb = new StringBuilder();
        var uses = new List<ToolUseRequest>();
        var served = new List<(string Id, string Name, string Input)>();
        var resultChars = new Dictionary<string, int>();
        foreach (var block in content)
        {
            if (block.TryPickText(out TextBlock? t) && t is not null) sb.Append(t.Text);
            else if (block.TryPickToolUse(out ToolUseBlock? u) && u is not null)
                uses.Add(new ToolUseRequest(u.ID, u.Name, JsonSerializer.SerializeToElement(u.Input)));
            else if (block.TryPickServerToolUse(out ServerToolUseBlock? s) && s is not null)
                served.Add((s.ID, ServerToolName(s), ServerToolInput(ServerToolName(s), s.Input)));
            else if (ServerResult(block) is { } r)
                resultChars[r.Id] = r.Chars;
        }
        var searches = served.Select(x => new ToolCallRecord(x.Name, x.Input, 0, resultChars.GetValueOrDefault(x.Id))).ToList();
        return (sb.ToString(), uses, searches);
    }

    private static string ServerToolName(ServerToolUseBlock s)
    {
        var e = JsonSerializer.SerializeToElement(s);
        return e.ValueKind == JsonValueKind.Object && e.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() ?? "server_tool" : "server_tool";
    }

    /// <summary>Compact input for a server tool call: the query for searches and fetches, {"codeChars":N} for code (dynamic filtering), else the key names.</summary>
    public static string ServerToolInput(string name, IReadOnlyDictionary<string, JsonElement> input)
    {
        var o = new JsonObject();
        if (name == "web_search")
            o["query"] = input.TryGetValue("query", out var qe) && qe.ValueKind == JsonValueKind.String ? qe.GetString() ?? "" : "";
        else if (name == "web_fetch")
            o["url"] = input.TryGetValue("url", out var ue) && ue.ValueKind == JsonValueKind.String ? ue.GetString() ?? "" : "";
        else if (input.TryGetValue("code", out var ce) && ce.ValueKind == JsonValueKind.String)
            o["codeChars"] = ce.GetString()!.Length;
        else if (input.TryGetValue("command", out var cm) && cm.ValueKind == JsonValueKind.String)
            o["commandChars"] = cm.GetString()!.Length;
        else
            o["keys"] = string.Join(",", input.Keys);
        return o.ToJsonString(TurnJson.Options);
    }

    /// <summary>A server-side tool result block of any kind (web_search_tool_result, code_execution_tool_result, ...): its tool_use_id and serialized size.</summary>
    private static (string Id, int Chars)? ServerResult(ContentBlock block)
    {
        var e = JsonSerializer.SerializeToElement(block);
        if (e.ValueKind != JsonValueKind.Object) return null;
        if (!e.TryGetProperty("type", out var ty) || ty.ValueKind != JsonValueKind.String || !(ty.GetString() ?? "").EndsWith("_tool_result", StringComparison.Ordinal)) return null;
        if (!e.TryGetProperty("tool_use_id", out var id) || id.ValueKind != JsonValueKind.String) return null;
        var len = e.TryGetProperty("content", out var c) ? c.GetRawText().Length : 0;
        return (id.GetString()!, len);
    }

    /// <summary>A paused response's content as request blocks: text, and the server_tool_use / web_search_tool_result blocks the API needs back to continue.</summary>
    public static List<ContentBlockParam> EchoPausedContent(IEnumerable<ContentBlock> content)
    {
        var assistant = new List<ContentBlockParam>();
        foreach (var block in content)
        {
            if (block.TryPickText(out TextBlock? t) && t is not null)
            {
                if (t.Text.Length > 0) assistant.Add(new TextBlockParam { Text = t.Text });
            }
            else if (block.TryPickServerToolUse(out ServerToolUseBlock? s) && s is not null)
                assistant.Add(JsonSerializer.Deserialize<ServerToolUseBlockParam>(JsonSerializer.Serialize(s))!);
            else if (block.TryPickWebSearchToolResult(out WebSearchToolResultBlock? r) && r is not null)
                assistant.Add(JsonSerializer.Deserialize<WebSearchToolResultBlockParam>(JsonSerializer.Serialize(r))!);
            else if (ServerResult(block) is not null && JsonSerializer.Deserialize<ContentBlockParam>(JsonSerializer.Serialize(block)) is { } other)
                assistant.Add(other);
        }
        return assistant;
    }

    /// <summary>The Anthropic SDK side of the tool loop: Messages.Create, content echo, tool_result turns.</summary>
    private sealed class SdkConversation(AnthropicClient client, string model, IReadOnlyList<IAgentTool> tools, List<MessageParam> messages, bool webSearch) : IToolConversation
    {
        private readonly List<ToolUnion> _toolDefs = BuildToolDefs(tools, webSearch);
        private readonly string _system = webSearch ? SystemPrompt + WebSearchRule : SystemPrompt;

        public async Task<ModelStep> NextAsync(bool withTools, CancellationToken ct)
        {
            var p = BuildParams(model, _system, _toolDefs, messages, withTools, TimeLine(DateTime.Now));
            var response = await client.Messages.Create(p, cancellationToken: ct);
            if (response.StopReason == StopReason.Refusal)
                throw new StageException("llm", "the model refused to answer");
            var (text, uses, searches) = ParseContent(response.Content);
            var ru = response.Usage;
            var usage = new LlmUsage(1, ru.InputTokens, ru.CacheCreationInputTokens ?? 0, ru.CacheReadInputTokens ?? 0, ru.OutputTokens,
                (int)(ru.ServerToolUse?.WebSearchRequests ?? searches.Count(x => x.Name == "web_search")));
            return new ModelStep(text, uses, response.Content, usage, searches, response.StopReason == StopReason.PauseTurn);
        }

        public void AddUserText(string text) => messages.Add(new UserMessageParam { Content = text });

        /// <summary>pause_turn: echo the content as returned, server tool blocks included, and send no new user turn.</summary>
        public void AddAssistantContent(ModelStep step) =>
            messages.Add(new AssistantMessageParam { Content = EchoPausedContent((IReadOnlyList<ContentBlock>)step.Raw!) });

        public void AddToolResults(ModelStep step, IReadOnlyList<(string Id, ToolResult Result)> results)
        {
            // No ToParam helper in the SDK: rebuild each content block as its *Param twin. Thinking signatures must be kept.
            var assistant = new List<ContentBlockParam>();
            foreach (var block in (IReadOnlyList<ContentBlock>)step.Raw!)
            {
                if (block.TryPickText(out TextBlock? t) && t is not null)
                {
                    if (t.Text.Length > 0) assistant.Add(new TextBlockParam { Text = t.Text });
                }
                else if (block.TryPickThinking(out ThinkingBlock? th) && th is not null)
                    assistant.Add(new ThinkingBlockParam { Thinking = th.Thinking, Signature = th.Signature });
                else if (block.TryPickRedactedThinking(out RedactedThinkingBlock? rt) && rt is not null)
                    assistant.Add(new RedactedThinkingBlockParam { Data = rt.Data });
                else if (block.TryPickToolUse(out ToolUseBlock? u) && u is not null)
                    assistant.Add(new ToolUseBlockParam { ID = u.ID, Name = u.Name, Input = u.Input });
            }
            messages.Add(new AssistantMessageParam { Content = assistant });
            var toolResults = new List<ContentBlockParam>();
            foreach (var (id, result) in results)
                toolResults.Add(BuildToolResult(id, result));
            messages.Add(new UserMessageParam { Content = toolResults });
        }

        public static Tool ToDefinition(IAgentTool t)
        {
            using var doc = JsonDocument.Parse(t.InputSchema);
            var root = doc.RootElement;
            var props = new Dictionary<string, JsonElement>();
            if (root.TryGetProperty("properties", out var pe))
                foreach (var prop in pe.EnumerateObject()) props[prop.Name] = prop.Value.Clone();
            var required = root.TryGetProperty("required", out var re)
                ? re.EnumerateArray().Select(x => x.GetString()!).ToList()
                : [];
            return new Tool
            {
                Name = t.Name,
                Description = t.Description,
                InputSchema = new() { Properties = props, Required = required },
            };
        }
    }
}

public sealed class ElevenLabsSpeechToText(HttpClient http, string? apiKey) : ISpeechToText
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(85);

    public async Task<string> TranscribeAsync(byte[] wav, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(apiKey)) throw new StageException("internal", "no ElevenLabs key configured");
        using var form = new MultipartFormDataContent
        {
            { new StringContent("scribe_v3"), "model_id" },
            { new StringContent("heb"), "language_code" },
            { new StringContent("false"), "tag_audio_events" },
            { new StringContent("false"), "diarize" },
        };
        var file = new ByteArrayContent(wav);
        file.Headers.ContentType = new("audio/wav");
        form.Add(file, "file", "turn.wav");
        using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.elevenlabs.io/v1/speech-to-text") { Content = form };
        req.Headers.Add("xi-api-key", apiKey);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Timeout);
        try
        {
            using var resp = await http.SendAsync(req, cts.Token);
            var body = await resp.Content.ReadAsStringAsync(cts.Token);
            if (!resp.IsSuccessStatusCode)
                throw new StageException("stt", $"HTTP {(int)resp.StatusCode}: {Trim(body)}");
            try
            {
                using var doc = JsonDocument.Parse(body);
                var t = doc.RootElement.GetProperty("text");
                return t.ValueKind == JsonValueKind.String ? t.GetString() ?? "" : "";
            }
            catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException)
            {
                throw new StageException("stt", $"unexpected response: {Trim(body)}", e);
            }
        }
        catch (HttpRequestException e) { throw new StageException("stt", $"network: {e.Message}", e); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new StageException("stt", "timed out"); }
    }

    internal static string Trim(string s) => s.Length <= 200 ? s : s[..200];
}

public sealed class ElevenLabsTextToSpeech(HttpClient http, string? apiKey, string voiceId) : ITextToSpeech
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    public async IAsyncEnumerable<ReadOnlyMemory<byte>> SynthesizeAsync(string text, [EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrEmpty(apiKey)) throw new StageException("internal", "no ElevenLabs key configured");
        var url = $"https://api.elevenlabs.io/v1/text-to-speech/{Uri.EscapeDataString(voiceId)}/stream?output_format=pcm_16000";
        var json = new JsonObject { ["text"] = text, ["model_id"] = "eleven_v4_turbo", ["language_code"] = "he" }.ToJsonString(TurnJson.Options);
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        req.Headers.Add("xi-api-key", apiKey);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Timeout);

        HttpResponseMessage resp;
        Stream stream;
        try
        {
            resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            if (!resp.IsSuccessStatusCode)
            {
                var body = await resp.Content.ReadAsStringAsync(cts.Token);
                var code = (int)resp.StatusCode;
                resp.Dispose();
                throw new StageException("tts", $"HTTP {code}: {ElevenLabsSpeechToText.Trim(body)}");
            }
            stream = await resp.Content.ReadAsStreamAsync(cts.Token);
        }
        catch (HttpRequestException e) { throw new StageException("tts", $"network: {e.Message}", e); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new StageException("tts", "timed out"); }

        using (resp)
        await using (stream)
        {
            var buf = new byte[8192];
            var have = 0; // bytes in buf not yet yielded (0 or 1 carried byte at the start)
            while (true)
            {
                int n;
                try { n = await stream.ReadAsync(buf.AsMemory(have), cts.Token); }
                catch (HttpRequestException e) { throw new StageException("tts", $"network: {e.Message}", e); }
                catch (IOException e) { throw new StageException("tts", $"network: {e.Message}", e); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new StageException("tts", "timed out"); }
                if (n == 0) break;
                var total = have + n;
                var even = total & ~1;
                if (even > 0)
                {
                    yield return buf.AsMemory(0, even).ToArray();
                    if (even < total) buf[0] = buf[even];
                    have = total - even;
                }
                else have = total;
            }
        }
    }
}
