using System.Globalization;
using System.Text.Json;

namespace Shamash.Pc;

/// <summary>
/// Test aid for long turns: waits and sends nothing itself (the keep-alive covers the phone). Registered only when
/// allowTextTurns is on, so the owner's PC never offers it to the model. Promotable to a background job like any long tool,
/// unless called with sync=true (the keep-alive scenario).
/// </summary>
public sealed class WaitForTestTool(TimeProvider? clock = null) : IBackgroundTool
{
    public const int MinSeconds = 1;
    public const int MaxSeconds = 120;

    public string Name => "wait_for_test";
    public string Description => "TEST TOOL, never for real requests: only call it when the user explicitly asks to wait N seconds as a test of long tool calls. Does nothing but wait the given number of seconds, then returns \"waited N s\".";
    public string InputSchema => """{"type":"object","properties":{"seconds":{"type":"integer","minimum":1,"maximum":120,"description":"How long to wait, 1 to 120"},"sync":{"type":"boolean","description":"Stay in the foreground even when long, default false"}},"required":["seconds"]}""";

    public bool CanPromote(JsonElement input) =>
        !(input.ValueKind == JsonValueKind.Object && input.TryGetProperty("sync", out var p) && p.ValueKind == JsonValueKind.True);

    public async Task<string> RunAsync(JsonElement input, CancellationToken ct)
    {
        if (ToolText.GetInt(input, "seconds") is not { } s || s < MinSeconds || s > MaxSeconds)
            return $"error: seconds must be a whole number from {MinSeconds} to {MaxSeconds}";
        await Task.Delay(TimeSpan.FromSeconds(s), clock ?? TimeProvider.System, ct);
        return string.Create(CultureInfo.InvariantCulture, $"waited {s} s");
    }
}
