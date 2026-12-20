# Tasks the PC agent must handle

Owner-maintained. This is the list of things the grandfather will ask Shamash to do on his
computer. Each entry drives what the PC service must be able to touch (apps, folders, accounts)
and what the test VM must have installed and seeded. Add tasks freely; the agent side reads this
file when deciding what tooling to build next and what to put in the VM snapshot.

Status values: `idea`, `specified` (enough detail to build), `tooling` (PC-side tool exists),
`tested-vm` (passes on the Windows VM with seeded data), `tested-real` (worked on his PC).

## The environment (fill in)

| Item | Value |
|---|---|
| Windows version on his PC | ? (10 / 11, Home / Pro) |
| Office | Office 2016 (installer ISO kept on D:\OFFICE2016; exact edition/licence to confirm); ABBYY FineReader 10/14/15 for OCR (owner's saba inventory, 2026-11-12) |
| Email | Classic (full) Outlook desktop with two accounts: university mail over POP3, Gmail over IMAP (owner, 2026-11-27) |
| Where his documents live | Live work is C:\Users\User\Desktop (~3,300 files, 9.6 GiB, project folders in Hebrew); C:\Users\User\Documents is small (~140 files: loose docs, scans, FineReader projects, a live PST); the archive is D:\Old D\Data\Documents (63k files, 221 GiB) and D:\Old D\Data\Desktop (14k files); Desktop/Documents/D: are also synced or listed on Google Drive. No OneDrive/Dropbox. Exclude D:\OFFICE2016, ABBYY trees, Outlook Files, D:\Old D\Users\<old user profile> (duplicates). |
| Document formats he uses | Legacy .doc (9,348) outnumbers .docx (8,109); .rtf 2,422; .pdf 19,819 (mostly scanned books, 185 GiB; 236 of 7,206 unique documents have no text layer); .tif/.jpg scans; .txt 372; almost no .xlsx/.pptx. Word ~$ lock files present on the Desktop. |
| Languages in his documents | Hebrew and English mixed in the same documents and file names (15% of names contain Hebrew); English summaries exist in the inventory |
| Printer / scanner | ? |
| Browser and default apps | ? |
| Other apps he relies on | ABBYY FineReader, AnyDesk, HP printing/fax, classic Outlook (PSTs, an ISP account) |
| Who else uses the PC | ? |
| Phone power (physical) | The Pixel 7 Pro's USB-C port has a weak grip: cables slide out (owner, 2026-11-28). The phone is meant to sit on a stand, always on, screen lit, so a loose cable means a dead phone within a day. Plan: a Qi wireless charging stand (Pixel 7 Pro charges wirelessly; `KioskPolicy` already keeps the screen on for BATTERY_PLUGGED_WIRELESS) or a cradle that clamps the cable; plus a not-charging watchdog in the app (see Tasks). |

## Task template

```
### <short name>                                   status: idea
Ask (Hebrew, as he would say it): "..."
Also phrased as: "...", "..."
What should happen: <steps the agent takes, in order>
Touches: <apps / folders / accounts>
Must never: <hard limits, e.g. delete, send without confirmation>
Spoken result: <what he hears when it is done / when it fails>
Confirmation needed: <none / before acting / before sending>
Seed data for the VM: <files or mail the test VM needs to have>
Done when: <observable check>
```

## Tasks

### Find a document by what it is about                 status: tested-vm
Ask: "תמצא בבקשה את המאמר על ירושלים בתקופה העות'מאנית"
Also phrased as: "תפתח את הקובץ שנקרא מכתב לעירייה", "המסמך שעבדתי עליו אתמול", "הקובץ שבשולחן העבודה"
What should happen: search his document folders by content (not just file name), rank, open the best match in Word, say what was found and where. The Windows Search query covers name, content, folder and modified date; the document reader is used to confirm candidates.
Touches: document folders (see environment), Word.
Must never: move or modify the file.
Spoken result: "מצאתי את X בתיקייה Y ופתחתי אותו" or "לא מצאתי, אולי תזכור מילה מהכותרת?".
Confirmation needed: none.
Seed data for the VM: ~50 .docx/.pdf in nested folders, a few on the same subject, Hebrew and English, some duplicates with different names.
Done when: the right file opens on screen.
Owner notes (2026-11-27): agreed. Tooling = a document text reader plus the Windows Search index (OS-maintained, never stale; query via the Search.CollatorDSO OLE DB provider), index only (owner decision 2026-11-27: no walk or other fallback; if the index is unavailable the tool returns a hard error and Shamash tells the user to try again in a minute). Claude keeps no index of its own. Verify on his PC: PDF content indexing and which folders are indexed.

### Translate a document                                status: tested-vm
Ask: "תעביר את המאמר הזה לאנגלית"
What should happen: take the open or just-found document, translate it, save a new file beside the original with a language suffix, open it.
Touches: Word, the document's folder.
Must never: overwrite the original.
Spoken result: "תרגמתי ושמרתי בשם X, זה פתוח עכשיו".
Confirmation needed: none.
Seed data for the VM: a few Hebrew and English articles with headings, footnotes, tables.
Done when: a new .docx exists with the translation and formatting kept.
Owner notes (2026-11-27): no cloud-side Office exists; do it locally without Word: read the .docx with OpenXML, translate paragraphs with Claude, write back into the same structure (styles, headings, tables, lists), save as a new file, open it in Word. Flip paragraph direction for Hebrew<->English. PDFs come out as a translated .docx. Complex layouts are the hard part; v1 = paragraphs, headings, tables, lists.
Verified in Word (2026-11-27): headings, styles and text preserved; RTL run flag fix needed and done.

### Organise and deduplicate a folder                   status: tested-vm
Ask: "תסדר לי את התיקייה של המאמרים"
What should happen: find exact and near duplicates, propose a grouping, ask before moving anything, then move (never delete) into subfolders or a `duplicates` folder.
Touches: document folders.
Must never: delete; move without saying what and where.
Spoken result: a short summary of what was moved.
Confirmation needed: before acting.
Seed data for the VM: the folder above with exact copies, older versions, "Copy of" files.
Done when: no file lost (count before = count after), duplicates grouped.
Owner notes (2026-11-27): describing a rearrangement by voice is not realistic. Design: he triggers, the agent proposes a plan (spoken 3-sentence summary + plain list on the PC screen), he approves, moves only, never deletes, with a move journal for undo. First slice: deduplication alone.
Owner notes (2026-11-27, later): the interesting files are .docx; the numerous .doc/.rtf/.pdf are cold storage. The saba consolidation plan is good, but he gave up on presenting it in full for approval, so the end result is Shamash consolidating the "salad" folders (סלט למיון וסידור / לסידור piles) piecemeal, a few files per sitting, with the grandfather saying yes or no by voice (see "Sort a messy folder piecemeal"). He may find an Office ISO for the VM. Guards: `find_duplicates` and the sorting tools refuse a folder with more than 3000 files (`maxOrganizeFiles`); `~$` lock files and `.lnk` shortcuts are skipped everywhere; default document roots stay Desktop and Documents, D: must be added explicitly.

### Help with email                                     status: tested-vm
Ask: "יש לי מייל חדש?", "תקרא לי את המייל מדני", "תענה לו שאני מסכים"
What should happen: read recent mail aloud (sender, subject, gist), draft replies, send only after he confirms.
Touches: his email client / account (see environment).
Must never: send without an explicit spoken confirmation; delete mail.
Spoken result: the draft read back, then "לשלוח?".
Confirmation needed: before sending.
Seed data for the VM: a test mailbox with a handful of Hebrew and English threads.
Done when: a reply arrives at a test address.
Owner notes (2026-11-27): interesting but low priority (Outlook COM is high complexity). If his mail is Gmail/IMAP the PC can read and send directly without Outlook; only Outlook desktop on Exchange needs COM or Graph. Decide after the environment table is filled.
Design note (2026-11-27): both accounts live in classic Outlook, and the POP3 account's only complete copy may be Outlook's local store, so the tools must drive Outlook itself (COM automation of the running Outlook in his session: enumerate the two stores, read Inbox items, create replies, send). Reading the Gmail account directly over IMAP would cover only half. Outlook's object-model guard may prompt on send or address access unless antivirus is current; verify on his PC. Cannot be tested on the VM without Office/Outlook; a throwaway Microsoft 365 trial or his own licence on the VM is the way to test it. Status is tooling until then.
Tooling: `list_mail_accounts`, `list_recent_mail`, `read_mail`, `draft_reply` (saves to Drafts), `send_draft` (only ids made by draft_reply) over Outlook COM in `OutlookTools.cs`; the prompt requires reading the draft back and a yes in the next turn; untested against real Outlook.

### Show a file in Explorer                             status: tested-vm
Ask: "תראה לי איפה הקובץ הזה נמצא", "תפתח לי את התיקייה של הקובץ"
Also phrased as: "באיזו תיקייה זה?"
What should happen: run `explorer.exe /select,"<full path>"`, which opens a new Explorer window at the folder with the file selected; say which folder it is in.
Touches: Explorer only.
Must never: modify the file.
Spoken result: "פתחתי את התיקייה Y, הקובץ מסומן".
Confirmation needed: none.
Seed data for the VM: any file.
Done when: an Explorer window with the file selected is in front.

### Open a file in its program                          status: tested-vm
Ask: "תפתח את הקובץ הזה", "תפתח אותו בוורד"
Also phrased as: "תפתח לי את המכתב"
What should happen: ShellExecute with the default verb (the file's registered app: Word for .docx, the PDF viewer for .pdf), then confirm aloud. If the file is already open, focus it instead (see "Bring a document to the front").
Touches: the default app for the type.
Must never: pick an app other than the default without asking.
Spoken result: "פתחתי את X".
Confirmation needed: none.
Seed data for the VM: a .docx, a .pdf, an .xlsx.
Done when: the document is open and in front.

### Is a document open?                                 status: tested-vm
Ask: "המכתב לעירייה פתוח עכשיו?"
Also phrased as: "האם הקובץ הזה פתוח?", "אני כבר עובד על המסמך הזה?"
What should happen: two checks, the first that answers wins. (a) Enumerate top-level windows and match the file name in the title (Word titles are "<name> - Word"). (b) The Windows Restart Manager API (RmStartSession / RmRegisterResources / RmGetList) tells which process holds the file; this works for any app without Office automation. If Word automation is available (depends on the Office edition, see environment table) also check Word's Documents collection by full path. Answer in Hebrew: open in Word / not open.
Touches: window list, Restart Manager, optionally Word.
Must never: open or close anything.
Spoken result: "כן, הוא פתוח בוורד" / "לא, הוא לא פתוח".
Confirmation needed: none.
Seed data for the VM: one document open in Word, one open in another app (PDF viewer), one closed.
Done when: correct answer for open, closed, and open-in-another-app cases.

### Bring a document to the front                       status: tested-vm
Ask: "תעביר אותי למסמך של המכתב", "תביא לי את המסמך לקדמה"
Also phrased as: "תעבור למסמך הפתוח"
What should happen: find its window (as in "Is a document open?"), restore it if minimized, bring it to the foreground with SetForegroundWindow. Windows refuses focus stealing from a background process, so use the AllowSetForegroundWindow / attach-thread-input or minimize-restore workaround (to be verified on the VM). With Word automation: Documents(path).Activate() plus Application.Activate.
Touches: window list, optionally Word.
Must never: open a second copy.
Spoken result: "המסמך מולך".
Confirmation needed: none.
Seed data for the VM: two documents open, the target behind another window and one minimized.
Done when: the document's window is the active window.

### Close a document                                    status: tested-vm
Ask: "תסגור את המסמך", "תסגור את המכתב ותשמור"
Also phrased as: "תסגור בלי לשמור"
What should happen: needs the Office edition decision. For Word/Excel with automation available: find the document by path and read its Saved flag. If there are unsaved changes ask aloud "יש שינויים שלא נשמרו, לשמור?" and close with SaveChanges accordingly; if no changes, close without asking. Without automation (other apps): only a WM_CLOSE to the window, which lets the app show its own save prompt, and tell him to answer on screen.
Touches: Word/Excel via automation, or the app's window.
Must never: discard unsaved changes without his spoken yes.
Spoken result: "שמרתי וסגרתי" / "סגרתי בלי לשמור" / "ענה על החלון שבמסך".
Confirmation needed: before discarding.
Seed data for the VM: an open dirty document and an open clean one.
Done when: dirty and clean documents both close correctly.
Owner environment (2026-11-27): Office 2016 is on his PC, so Word automation is available; blocked only on an Office for the VM.
Tooling: `close_document` (Word COM by path, Saved flag, save ask/yes/no; WM_CLOSE fallback for other windows); unit-tested only for guards, needs an Office VM or his PC for the real test.

### Sort a messy folder piecemeal                       status: tested-vm
Ask: "בוא נסדר את התיקייה סלט"
Also phrased as: "תעזור לי לסדר את הסלט למיון", "נמשיך לסדר", "כן", "לא, דלג", "תחזיר את זה", "מספיק להיום"
What should happen: `sort_folder_start` creates or resumes a session for the folder and lists the existing destination folders (under the Desktop). For each file `sort_folder_next` returns the newest unsorted file with a text excerpt and evidence from the other folders under the document roots: identical copies elsewhere (SHA-256), similar versions elsewhere (word 3-gram similarity >= 0.6), and the two folders whose documents are most similar in content. Shamash describes the file in one sentence and asks about ONE destination: an identical copy exists -> "move this copy to כפולים?"; a similar version exists in folder X -> "move it there?"; it looks like the documents in folder Y -> "move it there?"; otherwise a new folder. "כן" -> `sort_folder_move` (the file goes to the folder, its exact duplicates in the salad folder go to כפולים); "לא" / "דלג" -> `sort_folder_skip` (asked again next sitting, unless he says never); "תחזיר את זה" -> `undo_last_move`; after every 5 files Shamash says how many remain and asks whether to continue; "מספיק להיום" stops and says the session can be resumed. Sessions persist in `%LocalAppData%\Shamash\sort-sessions.json`.
Touches: the salad folder and the Desktop folders, the move journal.
Must never: delete or overwrite; move without a spoken yes; touch .doc/.rtf/.pdf content (they are listed by name and date only, no excerpt for .doc/.rtf).
Spoken result: "זה מכתב לעירייה מלפני שנה, להעביר לתיקייה מכתבים?" then "הועבר, נשארו 40".
Confirmation needed: before each move.
Seed data for the VM: a salad folder with ~30 mixed files (some exact copies of files in other Desktop folders, a few older versions, .doc and .pdf files) plus 5-6 topic folders with a handful of documents each.
Done when: files land in the right folders by voice, copies end up in כפולים, "תחזיר את זה" restores the last file and its copies, a restart resumes where it stopped.

### Editing the open Word document (second priority)

These tasks act on the document he is working in, at the place he put the cursor with the mouse. They come after the finding, sorting and mail tasks above. Every one of them works through the running Word (COM attach only, never start Word) and the `ActiveDocument`.

### Describe the open document                          status: tested-vm
Ask (Hebrew, as he would say it): "מה פתוח עכשיו?"
Also phrased as: "איפה אני במסמך?", "באיזה מסמך אני עובד?"
What should happen: `describe_active_document` attaches to the running Word (never starts one) and reads `ActiveDocument`: name, full path, saved flag, track-changes state, revision count, paragraph count, the paragraph under the cursor (first ~15 words) and the selected text if any. This is the "here" every editing tool below relies on: the cursor he put with the mouse.
Touches: the running Word, read only.
Must never: change anything in the document or the Word session.
Spoken result: "פתוח המסמך X, הסמן בפסקה 3 שמתחילה ב..., מעקב שינויים כבוי, יש שינויים שלא נשמרו".
Confirmation needed: none.
Seed data for the VM: a multi-paragraph .docx open in Word with the cursor placed by script, one variant with a selection and one with tracked changes.
Done when: with a document open and the cursor in paragraph 3, the tool reports that paragraph's opening words.

### Undo the last edit                                  status: tested-vm
Ask (Hebrew, as he would say it): "תבטל את מה שעשית", "תחזיר את זה כמו שהיה"
Also phrased as: "בטל", "תחזיר את המסמך לפני השינויים"
What should happen: `undo_last_edit` calls `ActiveDocument.Undo(n)` (default 1) and says what was undone. Before the FIRST edit of each document in a session, every editing tool takes a backup copy under `%LocalAppData%\Shamash\backups`; `restore_backup` writes `<name> (לפני שמש).docx` next to the original, never overwriting anything.
Touches: the active document, the backups folder.
Must never: overwrite the original or an existing file on restore; delete backups during the session.
Spoken result: "ביטלתי". Every editing tool below must mention "אפשר לבטל" in its spoken result.
Confirmation needed: none for undo; none for restore (it only adds a file).
Seed data for the VM: a document edited by two tools in a row.
Done when: undo reverts the last edit only, and restore creates the "(לפני שמש)" copy with the original content without touching the original.
VM run (2026-11-28): the rerun passed on build 6062bf20 (0.1.25): one undo reverted both line spacing and space after, and two undos took back a footnote plus an insert; undo does not cover the track-changes toggle by design.

### Paragraph spacing                                   status: tested-vm
Ask (Hebrew, as he would say it): "תעשה רווח של שורה וחצי"
Also phrased as: "רווח כפול בכל המסמך", "רווח אחרי פסקה", "תחזיר לרווח רגיל"
What should happen: scope is the selection if any, else the paragraph under the cursor, else ask "בכל המסמך או רק בפסקה הזאת?". Set `Range.ParagraphFormat.LineSpacingRule` (wdLineSpaceSingle = 0, wdLineSpace1pt5 = 1, wdLineSpaceDouble = 2; 4 is wdLineSpaceExactly, not one-and-a-half); "רווח אחרי פסקה" sets `SpaceAfter`. Read the value back after setting.
Touches: the active document.
Must never: change anything outside the scope he named; touch fonts or text.
Spoken result: "הרווח בפסקה הוא שורה וחצי, אפשר לבטל".
Confirmation needed: none for a paragraph or selection; before acting for the whole document.
Seed data for the VM: a document with a mix of paragraph styles and a table.
Done when: the rule reads back as set for exactly the scoped paragraphs.
VM run (2026-11-28): the rerun passed on build 6062bf20 (0.1.25): spacing with both values came back in one undo (rule 5, 10 pt).
Owner inbox (2026-11-28): "Change paragraph spacing to 1.5 lines".

### Track changes on/off                                status: tested-vm
Ask (Hebrew, as he would say it): "תדליק מעקב שינויים"
Also phrased as: "תכבה", "מעקב שינויים דולק?"
What should happen: `ActiveDocument.TrackRevisions` get and set; say the state before and after.
Touches: the active document's setting.
Must never: accept or reject existing revisions.
Spoken result: "מעקב שינויים היה כבוי ועכשיו הוא דולק, אפשר לבטל".
Confirmation needed: none.
Seed data for the VM: a document with tracking off and one with it on.
Done when: the property reads back as requested. Simplest of the set; first to build.
VM run (2026-11-28): the rerun passed on build 6062bf20 (0.1.25): on/off read back, result ends `not an undo step (set it back with set_track_changes)`.
Owner inbox (2026-11-28): "Turn track changes on/off".

### Review the suggested changes                        status: tested-vm
Ask (Hebrew, as he would say it): "בוא נעבור על השינויים המוצעים"
Also phrased as: "קבל", "דחה", "דלג", "קבל הכל מהמחבר הזה", "מספיק להיום"
What should happen: like the sorting sitting. `ActiveDocument.Revisions` is enumerated one at a time: type (insert / delete / format), author, date, the changed text with ~10 words of context; the tool selects the revision's `Range` so it is highlighted on screen. He says "קבל" / "דחה" / "דלג" / "קבל הכל מהמחבר הזה" / "מספיק להיום"; `Revision.Accept()` / `Reject()`. Tools: `review_changes_start`, `review_changes_next`, `review_changes_accept`, `review_changes_reject`, `review_changes_skip`, `review_changes_status`; `accept_all_changes` and `reject_all_changes` only after explicit confirmation with the count.
Touches: the active document.
Must never: accept or reject anything without his word per item or an explicit "all".
Spoken result: "הוספה של דני: '...', לקבל?" then "התקבל, נשארו 6".
Confirmation needed: before each accept or reject (his word per item); with the count before any "all".
Seed data for the VM: a docx with ~8 tracked revisions by two authors (add to `tools/seed-docs/gen.py`).
Done when: a sitting accepts 2, rejects 1, skips 1, stops, and resumes later at the skipped one.
Owner inbox (2026-11-28): "let's review all of the suggested changes". Most valuable of the set for an academic.
Design note (2026-11-28): easy on the Word side, hard on the sitting side. The tool owns the pointer (state file like sort-sessions.json); "קבל" always means the revision highlighted on screen, never one the model remembers. Per-item turns cost ~6 s each, so allow several answers in one turn ("קבל, דחה, קבל" for the next three, applied in order) and group answers ("כל השינויים של דני", "כל שינויי העיצוב") with a count confirmation. Stop and resume across days is expected, not an edge case.
VM run (2026-11-28): the rerun passed on build e0fe8c8a (0.1.25): a deletion is selected as its text and shown struck through (All Markup inline), and rejecting it left the text in the document.

### Add a footnote                                      status: tested-vm
Ask (Hebrew, as he would say it): "תוסיף הערת שוליים: ..."
Also phrased as: "תוסיף הערת שוליים אחרי המילים X"
What should happen: at the cursor, or after the words he names (Find within the paragraph under the cursor), `Footnotes.Add(Range, Text:=dictated)`. The dictated text is read back before inserting (STT errors in citations are likely); after inserting, the footnote number is spoken.
Touches: the active document.
Must never: insert before the read-back is confirmed; change other text.
Spoken result: "הוספתי הערת שוליים 4, אפשר לבטל".
Confirmation needed: before acting (the read-back).
Seed data for the VM: a document with a few existing footnotes and a paragraph with a distinctive phrase.
Done when: the footnote exists at the right place with the confirmed text and the right number; undo removes it.
VM run (2026-11-28): the rerun passed on build 6062bf20 (0.1.25): footnote at the cursor and after_words each undone in one step.
Owner inbox (2026-11-28): "Add a footnote".

### Insert a picture                                    status: tested-vm
Ask (Hebrew, as he would say it): "תכניס כאן את התמונה של ..."
Also phrased as: "שהטקסט יזרום מסביב", "מעל ומתחת", "יותר קטן"
What should happen: `search_documents` needs image kinds (jpg/png/tif) and the Pictures folder as a root; then `InlineShapes.AddPicture(path)` at the cursor. "שהטקסט יזרום מסביב" converts it to a Shape with `WrapFormat.Type` = wdWrapSquare (0) or wdWrapTight (1); "מעל ומתחת" = wdWrapTopBottom (4); "יותר קטן" uses `ScaleWidth` / `ScaleHeight`.
Touches: the Pictures folder (read), the active document.
Must never: modify or move the picture file.
Spoken result: which picture and where: "הכנסתי את התמונה X אחרי הפסקה שמתחילה ב..., אפשר לבטל".
Confirmation needed: before acting when more than one picture matches.
Seed data for the VM: a few images with Hebrew names in Pictures, one pair with similar names.
Done when: the picture is at the cursor with the requested wrapping and size.
Owner inbox (2026-11-28): "Insert picture so and so here (incl text flow)".
VM run (2026-11-28): all picture cases (search, insert inline and floating, wrap, cm read-back, undo, selected picture) and the `word-picture` scenario passed on build cac39739 (0.1.25).

### Insert a special character                          status: tested-vm
Ask (Hebrew, as he would say it): "תכניס סימן הפסקה"
Also phrased as: "קו מפריד ארוך", "השם עם נקודה", describing the character in words
What should happen: the model maps his description to a Unicode character; `insert_text_at_cursor` (`Selection.TypeText`) inserts it after a read-back of the character's name. For Hebrew niqqud, combining marks go AFTER the base letter, and some fonts lack them.
Touches: the active document.
Must never: insert before he confirmed the named character.
Spoken result: "הכנסתי קו מפריד ארוך, אפשר לבטל".
Confirmation needed: before acting (name the character).
Seed data for the VM: a paragraph with the cursor placed; a Hebrew word for the niqqud case.
Done when: the right code point is in the document at the cursor.
Design note (2026-11-28): this is a model-knowledge task; the tool is trivial.
Owner inbox (2026-11-28): "I want to add a special character (proceeds to describe it)".

### Copy a paragraph from another document              status: tested-vm
Ask (Hebrew, as he would say it): "תעתיק לכאן את הפסקה על X מהמסמך Y"
Also phrased as: "הפסקה השלישית ממסמך Y", "בלי עיצוב"
What should happen: spot the paragraph together, on screen. `search_documents` for Y; open Y read-only but VISIBLE in Word and bring it to the front; locate the candidate paragraph by number ("הפסקה השלישית") or by content (first words / topic); select it so it is highlighted (`Range.Select()`), and ask "זאת?". On "לא" move the highlight to the next candidate (or take his hint: "יותר למטה", "הפסקה עם ..."); on "כן" copy with `Range.FormattedText` into the remembered cursor position of the target document (keeps formatting), or plain text when he says "בלי עיצוב", then bring the target document back to the front. The read-back is the highlight itself, not spoken text.
Touches: Y (read only, visible), the active document.
Must never: modify Y; type into Y; lose the target cursor position while Y is in front.
Spoken result: "זאת?" per candidate; then "הדבקתי את הפסקה מתוך Y במקום שהסמן היה, אפשר לבטל".
Confirmation needed: before acting, by "כן" on the highlighted paragraph.
Seed data for the VM: two documents with distinct, numbered paragraphs, one with heavy formatting; a case where two paragraphs match the words he gives.
Done when: the wrong candidate is rejected and the next one highlighted; the chosen paragraph lands at the original cursor with formatting (or plain); Y is byte-identical; the target is in front again.
Owner inbox (2026-11-28): "Copy the paragraph so and so from document so and so here". Owner note (2026-11-28): the model can push back with "let's spot the paragraph together": switch to that document, mark the paragraph, ask "is that it".

Design note (2026-11-28, owner + Fable): all editing goes through predefined tools with fixed contracts, never free-form COM scripting by the model (blast radius on his real files and mail, testability, latency, untrusted document text). Every mutating tool acts only on the ActiveDocument identified by full path, takes a backup before the first edit, is undoable, and reads back dictated text before inserting. Regression protection before any of these ships: (1) a direct tool-invocation harness on the VM (run one tool with a JSON input, assert the exact result and the file/Office state, no model), (2) a scenario suite replaying the owner's phone session of 2026-11-28 as text turns asserting tool sequences and end state, not wording, (3) the model version pinned and bumped deliberately.
VM run (2026-11-28): the rerun passed on build e0fe8c8a (0.1.25): cases 9 to 13 gave the documented texts, source opened before and after the target, one undo, source hash and `Saved` unchanged, and `word-copy-paragraph` passed 1/1.

### Word's Document Recovery pane                       status: tested-vm
Ask (Hebrew, as he would say it): none; Shamash notices it. He may say "וורד מראה משהו משמאל".
Also phrased as: "מה זה החלון הזה בוורד?"
What should happen: after a Word crash or power loss, Word opens with the "Document Recovery" pane listing autosaved files; it blocks nothing, but it confuses him and sits there until clicked. Detection, two independent signals: (a) AutoRecover files present (`Application.Options.DefaultFilePath(wdAutoRecoverPath)`, `*.asd`, with their modified times); (b) the pane itself, through the UI Automation tree of the Word window (name "Document Recovery"; the dialog probe does not see it because it is a task pane, not a `#32770` dialog). When seen, the first Word-related reply of the session adds: "וורד מציע לשחזר קובץ ששמרת אוטומטית (X מאתמול). לפתוח את הגרסה המשוחזרת, או לסגור את ההצעה?" On "לפתוח": open the .asd (`Documents.Open`) as a new document next to the original and say both are open; on "לסגור": close the pane (UI Automation Close button, or `CommandBars.ExecuteMso("DocumentRecoveryClose")` if it exists; verify on the VM) and leave the .asd alone. Never delete .asd files.
Touches: the running Word, the AutoRecover folder (read).
Must never: delete or overwrite a recovered or original file; dismiss the pane without asking.
Spoken result: the question above, then "פתחתי את הגרסה המשוחזרת" or "סגרתי את ההצעה, הקובץ המשוחזר נשאר במקום".
Confirmation needed: before acting (either choice is his).
Seed data for the VM: kill WINWORD with a modified unsaved document open, then start Word; the pane appears. Test tooling must stop using Stop-Process on Word for cleanup (use `Application.Quit(SaveChanges:=0)`), so snapshots and runs do not carry this pane by accident.
Done when: with the pane up, the reply mentions it; "לסגור" removes it and the .asd survives; "לפתוח" opens the recovered copy without touching the original.
Owner note (2026-11-28): the agent session left Word open with the recovery pane; special-case it ("you have files pending, should we recover them?").
VM run (2026-11-28, 0.1.25 with the keyboard answer): the keep-files question (UI Automation cannot read it) is answered by the tool with Alt+Y, Enter: `close` gave `recovery pane closed (UI Automation; Word asked whether to keep the recovered files; answered Yes (keyboard: Alt+Y, Enter)); verified: not shown; autosaved files left untouched: 2`, no question or pane left on screen, both `.asd` files survived; after Quit(0) and a restart the Start screen offer returned, `check` and `open` passed.

### Reported from his PC on the first day (2026-12-01)

### Open or focus a program                              status: tested-vm (0.1.29: scenario on the Office VM, 2026-12-01)
Ask: "פתח לי את האאוטלוק", "תפתח את וורד"
Also phrased as: "תביא לי את האאוטלוק", "איפה האאוטלוק?"
What should happen: a tool that starts a named program (Outlook, Word, Explorer, the PDF viewer) or brings its existing window to the front (same focus workaround as "Bring a document to the front"). The model answered "I cannot open the Outlook window yet" and logged a missing feature; a minute later Outlook was already open and it described where to click instead.
Touches: the program's window; starts it if not running.
Must never: open a second Outlook instance; start anything not on a short allowlist.
Spoken result: "האאוטלוק מולך".
Confirmation needed: none.
Seed data for the VM: Outlook closed, then Outlook open behind Word.
Done when: both cases end with the program's window active.

### Read a mail attachment                               status: tested-vm (0.1.29: scenario on the Office VM, 2026-12-01)
Ask: "מה חוות הדעת שבמייל?", "תקרא לי את הקובץ שמצורף למייל"
Also phrased as: "מה כתוב בקובץ ששלחו לי?"
What should happen: `read_mail` lists the attachments with ids; a tool saves a chosen attachment to a fixed folder under Documents (never overwriting, `(2)` suffix) and returns the path so the document tools can read or open it. The first day he asked for an opinion that was a .docx attached to an email; the model could only report that attachments are out of reach, and he opened it by hand.
Touches: Outlook (read), one new file under Documents.
Must never: run an attachment; save outside the folder; delete the mail.
Spoken result: "שמרתי את הקובץ המצורף ואני קורא אותו".
Confirmation needed: none for .docx/.pdf/.txt; anything else is refused with a plain explanation.
Seed data for the VM: a mail with a .docx and a .pdf attached in the private PST fixture.
Done when: the attachment's content is read aloud and the saved copy sits under Documents.

### Change Word's view                                   status: tested-vm (0.1.29: scenario on the Office VM, 2026-12-01)
Ask: "תחזיר את וורד למצב רגיל", "המסמך נראה מוזר"
Also phrased as: "וורד נראה אחרת", "איך חוזרים לעמוד הרגיל?"
What should happen: he moved from Print Layout to Read Mode by accident (a stray click or the status-bar view buttons) and could not get back. A tool sets the active window's view (`ActiveWindow.View.Type = wdPrintView`, leaving Read Mode first with `ActiveWindow.View.ReadingLayout = False`), reports the current view, and optionally zoom (`View.Zoom.Percentage`). `describe_active_document` should mention the view when it is not Print Layout so the model notices without being asked.
Touches: the Word window's view only.
Must never: change the document.
Spoken result: "החזרתי את וורד לתצוגה הרגילה".
Confirmation needed: none.
Seed data for the VM: a document open in Read Mode, another in Web Layout at 50% zoom.
Done when: both return to Print Layout at 100% and the description names the view.

### Word's Protected View                               status: tested-vm (0.1.29: scenario on the Office VM, 2026-12-01)
Ask: "כמה מילים יש במסמך?", "תקרא לי את המסמך" (on a file that came by mail or download)
Also phrased as: "למה אתה לא רואה את המסמך?"
What should happen: a .docx opened from an email attachment or a download opens in Protected View (yellow bar, "Enable Editing"). There `Application.ActiveDocument` throws and the document tools see nothing, so even a word count fails. Detect it (`Application.ProtectedViewWindows.Count > 0`, `ActiveProtectedViewWindow.Document` gives the path), and do two things: (a) answer read-only questions without leaving Protected View, by reading the file from disk (the existing .docx reader) or through `ActiveProtectedViewWindow.Document` where Word allows it (verify on the VM what that object exposes: text and statistics are believed readable, editing is not); (b) when he wants to edit, say that Word is protecting the file because it came from outside, and only on his word call `ActiveProtectedViewWindow.Edit()` (the same as the Enable Editing button). `describe_active_document` must say "פתוח בתצוגה מוגנת" so the model knows why its edits are refused. Seen on his PC on the first day (2026-12-01).
Touches: the Word window; the file on disk is only read.
Must never: strip the mark-of-the-web from the file; enable editing without asking; edit a document while it is in Protected View.
Spoken result: "המסמך פתוח בתצוגה מוגנת כי הגיע מבחוץ. יש בו 1,200 מילים" / "לאפשר עריכה?".
Confirmation needed: before Enable Editing.
Seed data for the VM: a .docx with the Zone.Identifier stream set (download it inside the VM or write the stream), opened in Word.
Done when: the word count and a read-aloud work while the yellow bar is still up, and "כן, תאפשר עריכה" removes the bar.

### Long tools must not drop the phone                  status: tested-vm+emulator (0.1.31: PC `working` keep-alive every 5 s during tool and model stages; phone idle timer 60 s reset by every message, no idle limit once audio plays, 5-min hard cap with "זה לוקח יותר מדי זמן"; find_duplicates near pass capped at 20,000 chars/file, PDFs over 5 MB skipped, 20 s budget, `near-duplicate check: partial (time budget)`; plan file brought to front; test-only `wait_for_test` tool behind allowTextTurns and a debug-only phone TURN broadcast for text turns; emulator 70 s and 120 s turns held WORKING and replied, suite scenario `long-tool-keepalive` saw 13 keep-alives)
Ask: "יש לי תיקייה פתוחה שנקראת X, תעשה תוכנית כדי לסדר אותה" (seen on his PC 2026-12-01 11:57: the first-day "סלט למיון וסידור" turn)
What happened: `find_duplicates` on a 172-file books folder took 56 s (the near-duplicate pass reads the full text of every .pdf/.docx/.txt), the phone's reply timeout is 60 s (`linkReplyTimeoutMs`), so the phone gave up with "אין חיבור" (a timeout is classed as no network) and the PC logged `turn: cancelled at llm`. The plan file had already been written and opened in Notepad behind Word, and the reply that would have explained it never came.
What should happen: (a) the PC sends a keep-alive while a tool or the model is still running, `{"type":"working","stage":"tool"|"llm","name":"<tool>","ms":N}` every 5 s (docs/link-protocol.md), and the phone resets its reply timer on every message from the PC, keeps the "רגע..." screen, and only fails after a hard cap of 5 minutes with its own message ("זה לוקח יותר מדי זמן"); (b) `find_duplicates` gets a time budget: the near-duplicate pass reads at most the first 20,000 characters of each file, skips PDFs over 5 MB, and stops after 20 s, saying in the result `near-duplicate check: partial (time budget)`; exact duplicates (size + hash) are always complete; (c) a tool that overruns the budget is still reported, never silently cut; (d) the plan file that `find_duplicates` opens must be brought to the front with the same focus workaround as `focus_document` (today it opens behind the active window), and the result line says so.
Must never: fail the turn on the phone while the PC is still working and the socket is alive; skip exact duplicates.
Spoken result: unchanged; the phone simply waits.
Confirmation needed: none.
Seed data for the VM: a folder with 150 PDFs of 1-3 MB (generated) plus the existing dedup seed.
Done when: the scenario's turn with that folder completes with a reply and the phone test (emulator, `tools/pclink`) shows no timeout at 90 s of tool time; the plan file is in front.

### What time is it                                      status: tested-vm (0.1.36: date and time as the last system block, Hebrew weekday; prompt rule to answer without a tool; covered by unit tests and the suite run, no dedicated scenario)
Ask: "מה השעה?" (asked on the emulator sanity turn 2026-12-01; the model filed a missing feature)
What should happen: the system prompt carries the PC's current local date and time at the start of every turn (the Hebrew weekday and date too), so "מה השעה", "איזה יום היום" and "מה התאריך" are answered without a tool; nothing is logged as missing.
Must never: guess the time from training data.
Spoken result: "השעה שבע ורבע בערב, יום שני".
Done when: a scenario asks the time and no tool is called and no missing feature is filed.

### Web search for fact questions                       status: tested-vm (0.1.36: Anthropic server-side `web_search_20260209`, max 2 per turn, prompt rule, "בדקתי" prefix, searches recorded as tool calls; scenarios `web-search-fact` and `web-search-not-for-documents` pass on the VM, suite 23/23)
Ask (Hebrew, as he would say it): "כמה טביעות חותם למלך ידועות היום?", "מה מקור המילה Score?", "מה פורסם לאחרונה על החותם לשלמית?"
What should happen: the Claude request carries Anthropic's server-side web search tool (`web_search_20260209` for the current model; no page fetching, no scraping code), capped at 2 searches per turn. Prompt rule: search only for facts the model is not sure of, for recent events, or when he asks to check; never for his documents or mail, which stay on the PC; when a search was used, say so in one word ("בדקתי") and give the answer in the same short spoken style, no URLs read aloud. The turn record lists the searches like tool calls (query, ms) so the server shows them. The system prompt also carries the current date and time (the "What time is it" item), so "last month" and "today" make sense.
Touches: `pc/Shamash.Pc.Core/Conversation.cs` (tool list, prompt), the Anthropic client (server tool blocks in the response, citations ignored for speech), turn record.
Must never: search with text from his documents or mail; read URLs aloud; search on every question (latency: a search adds 3-6 s to an 8 s turn).
Spoken result: the answer, prefixed by "בדקתי" when a search ran.
Confirmation needed: none.
Seed data for the VM: none.
Done when: a VM scenario asking a recent-fact question shows one search in the record and "בדקתי" in the reply; a question about the open document shows no search; unit tests cover parsing of server-tool blocks.
Note 2026-12-07: `pause_turn` is handled: the tool loop appends the paused assistant content and repeats the request, up to 3 continuations per model call, each counted in the usage calls (unit tested; not seen from the real API yet).


### General questions and answer provenance             status: tested-vm (2026-12-07; scenarios fact-from-memory, web-search-fact, web-search-not-for-documents pass on 0.1.41-rc2: `GeneralQuestionsRule` in the system prompt, `WebSearchRule` extended; unit tests; scenario `fact-from-memory` written, not yet run on the VM)
Ask (Hebrew, as he would say it): "מה מקור המילה אפיגרפיה?", "מה זאת מערת אלטמירה?", "ומי צייר את הציורים האלה?", "כמה טביעות חותם למלך ידועות?"
What should happen: questions about the world (history, language, science, places, people, words) are a normal use next to documents and mail. The answer is built to be followed by ear: the core first and short, one or two sentences of detail, then an offer to go deeper ("רוצה שאפרט?") instead of a long lecture; a follow-up question continues the same topic; numbers and names are said clearly, no lists heavy with digits. Every answer to a fact question opens with one short phrase saying where it comes from, so he hears it first: from what the model knows, "מהזיכרון הכללי שלי:" or "לפי מה שאני זוכר:"; from a web search, "בדקתי ב" and the site or work named in words (ויקיפדיה, אתר האוניברסיטה העברית, Britannica), never a URL; if it searched and found nothing solid, it says the search did not settle it and gives its best recollection marked as such. The phrase is only for fact questions, never for his documents, mail or the assistant's own actions; documents and mail are still never searched on the web.
Touches: `pc/Shamash.Pc.Core/Conversation.cs` (`GeneralQuestionsRule`, `WebSearchRule`).
Must never: read a URL aloud; add the provenance phrase to an answer about his documents, mail or an action; give a long lecture without offering first; search the web about his documents or mail.
Spoken result: "מהזיכרון הכללי שלי: מערת אלטמירה בספרד, עם ציורי קיר בני כמעט שלושים אלף שנה. רוצה שאפרט?"
Confirmation needed: none.
Seed data for the VM: none.
Done when: scenario `fact-from-memory` shows a provenance phrase in the reply of a general question with no document tool called; unit tests check the prompt carries both rules.

### Phone: say "nothing heard"                           status: built (0.1.36: ErrorKind.NOTHING_HEARD "לא שמעתי, נסה שוב" shown 3 s and a bundled clip `nothing_heard.mp3` played on an empty transcript, double taps included; PC turn record carries `audioMs`; unit-tested both sides, emulator smoke only, real-phone check pending)
Ask: none; app behaviour. He presses, nothing is transcribed (a double tap, a hold, or too quiet), and the phone silently returns to the idle button.
What should happen: when the transcript comes back empty the phone shows and says "לא שמעתי, נסה שוב" (grey, like an error, 3 s), then idle. The PC adds the recording length (ms of audio received) to the turn record so an empty turn can be told apart on the server: 400 ms = a double tap, 6 s of silence = a mic or volume problem. Ask him how he presses; if he holds while speaking, `ShamashConfig.triggerMode = HOLD` is the fix.
Touches: phone SessionController and screen, PC turn record (`audioMs`), docs/link-protocol.md if the phone needs a signal (it already sees the empty transcript).
Must never: speak for a sub-second double tap that was clearly accidental? No: say it anyway, consistency matters more for him than silence.
Spoken result: "לא שמעתי, נסה שוב".
Done when: an emulator turn with silent audio shows the text and plays the line; the server record carries `audioMs`.

### Background jobs for long tools                       status: tested-emulator (2026-12-07: PC and phone unit tests green; VM scenario `long-tool-background` passes on 0.1.40-rc1; end to end on the emulator against the VM PC: a 40 s `wait_for_test` was promoted at 15 s, the turn ended with "still working", and the "סיימתי" notify arrived on the phone's listen socket, was shown and acked; real phone pending)
Ask: the same "תעשה תוכנית כדי לסדר את התיקייה" on a big folder; with the keep-alive he waits in front of a yellow pulse for a minute with no voice.
What should happen: a tool that is still running after about 15 s is promoted to a background job: the tool call returns `still running as job N; tell him you will report back`, the model says "אני בודק את התיקייה, זה ייקח דקה, אני אגיד לך כשאסיים", and the turn ends. When the job finishes the PC appends its result to the conversation history and pushes `{"type":"notify","text":...}` plus audio; the phone speaks it when idle (or right after the current turn) on the green reply screen. While a job runs the system prompt carries "job N (<tool> on <folder>) running for 40 s" so a button press gets "עדיין בודק" instead of a second scan; "תעצור" cancels it. Short runs stay synchronous exactly as today. Follow-ups ("אז מה מצאת?") work because the result is in history.
Touches: PC turn pipeline and link protocol (`notify`), phone idle-state speech, docs/link-protocol.md.
Must never: run the same job twice for the same ask; speak a notify while he is recording; lose a job result when the phone was disconnected (keep it for the next connection).
Spoken result: "סיימתי: מצאתי 12 כפילויות, התוכנית פתוחה על המסך".
Confirmation needed: none.
Built 2026-12-07 (design decisions):
- Promotion: `JobManager` (`pc/Shamash.Pc.Core/Jobs.cs`) wraps every tool that implements `IBackgroundTool`; threshold 15 s, env `SHAMASH_JOB_PROMOTE_SECONDS` or config `jobPromoteSeconds`. Promotable: `find_duplicates`, `apply_plan`, `undo_plan`, `translate_document`, `wait_for_test` (`sync: true` keeps a call in the foreground; the keep-alive scenario uses it). Not promotable: everything that asks or confirms (`sort_folder_*`, `copy_paragraph_*`, `review_changes_*`, `close_document`, `send_draft`, Word edits) and all fast tools.
- Destructive tools: `apply_plan` and `undo_plan` are promotable but `MustFinish`: they run under the job's own token, so neither the turn ending, a phone cancel nor a disconnect stops them half way (the move journal is written either way). Read-only promotable tools are cancelled if the turn is cancelled before promotion. A PC service stop cancels read-only jobs and not `MustFinish` ones.
- The tool result to the model is `still running as job N; tell him you will report back`; the turn record shows `promoted to job N`; the same tool and arguments while its job runs returns `job N still running` and starts nothing. A system-prompt sentence tells the model what to say; no "job N running for 40 s" line in the prompt (the tool result carries it), and no "תעצור" cancel yet.
- Finish: the job waits until no turn is running, then one summary model call (tools off, same history) produces the "סיימתי: ..." text; note (user role, `[הודעת מערכת, לא מהמשתמש] ...`, result cut at 4000 chars) and summary (assistant role) are appended to the history, so follow-ups work. If the call fails, the fixed sentence "סיימתי, אבל לא הצלחתי לסכם. תשאל אותי מה מצאתי." is used. The audio is synthesised like a reply (skipped for a `noTts` text turn).
- Delivery: the phone had no connection while idle (one socket per turn), so it now keeps a `listen` socket (hello `mode: "listen"`); the PC pushes `{"type":"notify","id","jobId","text","sampleRate","audio":<base64 PCM>}` and keeps it until `{"type":"notify_ack","id"}` (resent on every new connection; the phone re-acks ids it already played). The phone plays only at IDLE (an error screen counts as busy until tapped), queues the rest in order, and a tap silences and acks. In-memory only on both sides: a PC restart loses pending jobs and notifies.
- Record: dedicated `job` record uploaded to the home server (`turnId` `pclink-<time>-job<N>`, same table as turns; `docs/home-protocol.md`), log lines `job N: done in 73 s`, `notify N: ...`.
- Suite: scenario `long-tool-background` (`wait_for_test` 40 s, turn ends within 35 s, `expect_notify` via `client.sh --listen`).
Done when: an emulator turn with `wait_for_test` 90 s ends within 20 s with the "I will report back" reply and the notify arrives and is spoken when the job ends; the suite scenario asserts the tool sequence.

### The button cancels while working                     status: backlog (proposal 2026-12-01; owner unsure, keep the UI simple)
Ask: he changes his mind, or the PC is doing something long he did not want: "לא, עזוב".
What should happen: no new control. Pressing the one button while the screen is WORKING (and only after it has been WORKING for at least 3 s, so a double tap does not cancel) cancels the turn: the phone sends `{"type":"cancel"}`, shows and says "ביטלתי", and returns to idle; the PC stops the tool loop at the next tool boundary (a running COM call finishes, nothing new starts), logs `turn: cancelled by phone`, and leaves history consistent (the user turn stays, with a note that it was cancelled). Pressing while SPEAKING keeps today's behaviour.
Touches: phone SessionController and screen hint ("לחץ לביטול" under the pulse after 3 s), link protocol (`cancel`), PC turn pipeline.
Must never: cancel on the press that ends recording; cancel a confirmed destructive step half-way (apply_plan runs to completion or is undone, never left partial).
Spoken result: "ביטלתי".
Done when: an emulator test presses during a `wait_for_test` 60 s turn and the PC logs the cancel within 2 s; unit tests on both sides.

### Rotate a picture in Word                             status: tested-vm (0.1.30: `rotate_picture`; the `word-rotate-picture` scenario and direct cases 17f-17l pass on the VM: an inline picture converts to a floating one with wrap "in front of text", size and anchor kept, undo walks back to inline)
Built 2026-12-01: `rotate_picture` in `WordPictureTools.cs` (rotation is added to the shape's current one and kept within 0 to 360; an inline picture is converted with `ConvertToShape()` inside the same undo record and the result adds `; wrap changed to <actual wrap>`). Unit tests cover only the static parts (degrees, rotation arithmetic, wording, registration, prompt) because the COM side has no fake seam; still to verify on the VM: cases 17f to 17l and the `word-rotate-picture` scenario, in particular that the converted shape keeps its position and size and the wrap Word gives it.
Ask: "בוורד יש תמונה. אתה יכול לסובב אותה?" (his PC, 2026-12-01)
Also phrased as: "תסובב את התמונה", "התמונה הפוכה"
What should happen: `rotate_picture` with `degrees` (90, -90, 180, or any number) on the selected picture, else the last inserted one (the same resolution rule as `set_picture_wrap`): `Shape.Rotation` / `InlineShape` converted to a shape if needed (verify on the VM whether inline shapes rotate in Word 2016; `InlineShape.ConvertToShape()` is the fallback and changes the wrap, which the result must say). One undo step. The model reads back "סובבתי את התמונה ב-90 מעלות" and that it can be undone.
Touches: the picture only.
Must never: move or resize the picture; rotate when no picture is selected or remembered (ask instead).
Spoken result: "סובבתי את התמונה ב-90 מעלות, אפשר לבטל".
Confirmation needed: none.
Seed data for the VM: the `word-picture` seed with one inserted picture.
Done when: the picture is rotated, `undo_last_edit` restores it, the scenario passes.

### Reading what is on the screen on the first ask       status: tested-vm (0.1.30: prompt rule; the `screen-read-first` scenario passes with the new seed picture `שלט בכניסה.png`, which carries Hebrew text; the first version of the scenario used a text-less picture and the model filed a missing feature after looking, so the prompt also says "no text" is an answer, not a missing feature)
Ask: "אתה יכול להגיד לי מה הטקסט שנמצא בתמונה?" (his PC, 2026-12-01: the first ask was logged as a missing feature; the second, which named the business card on screen, used `look_at_screen` and read the address correctly)
What should happen: when he asks what is written in a picture, on the screen, in a window or "here", the model calls `look_at_screen` first and only reports a missing feature if the screenshot does not show it. System-prompt sentence plus a scenario with a picture open in the Photos app or in Word.
Must never: answer from memory about what a picture shows.
Done when: the first ask of the day's wording calls `look_at_screen`.

### Phone feedback and test tooling

### Phone updates itself (device owner)                  status: tested-emulator (2026-12-05: a device-owner debug build updated itself 9.0.5 to 9.0.6 from a host-served feed via the UPDATE broadcast, came back as HOME still device owner and reported "installed"; no-op path "up to date"; a differently signed APK refused with "update: failed signer mismatch"; not yet on the phone, and Update now outside the window only by unit test and the broadcast)
Ask (owner): "Obtainium doesn't auto-update?" It cannot: on a stock phone it downloads and notifies, and someone taps Install. With the app as device owner, `PackageInstaller` installs without a prompt.
What should happen: the app checks GitHub Releases (`/repos/BackSlasher/shamash/releases/latest`, the `shamash-<version>.apk` asset) at start and every 6 hours. A newer version name is downloaded to the app's cache (a few MB) whenever found. Install only when all hold (or, hard rule 2026-12-05, when the version was first seen 48 h ago or more and the session is idle, whatever the window): the app is device owner; the APK's versionCode is above the running one; the APK's signing certificate equals the running app's own (so a debug build only ever installs debug builds and the release key is never swapped); the local time is in the 03:00-05:00 window (the PC's window); the session is IDLE and nothing is recording or speaking. The install goes through a `PackageInstaller` session committed to a receiver; the system kills the process and, because the app is HOME, starts the new version. The maintenance menu's "Check for updates" becomes "Update now" when device owner: same check and install, no window, progress and result shown as the notice; without device owner it keeps opening Obtainium. Every step logs one line (`update: ...`) and the last result is a Status row and a field in the phone heartbeat (`update`: `idle`/`downloaded <v>`/`installed <v> at <time>`/`failed <why>`). A debug build takes the feed URL from `-PupdateFeedUrl` (BuildConfig, blank in release) so the emulator can be fed from the host; release accepts only `https://` URLs.
Touches: new `update/` package on the phone (feed, download, verify, install), MaintenanceMenu/MainActivity, HomeSync heartbeat, README (release notes and the Obtainium section), docs/home-protocol.md if the heartbeat field is documented there.
Must never: install an APK whose signer differs from the running app; install while a turn is in progress; download over and over (one download per version, kept until installed or superseded); install the same version twice; show anything on the grandfather's screen; crash when GitHub is unreachable or rate-limited (log and retry at the next period).
Spoken result: none; the phone just comes back on the new version.
Confirmation needed: none at night; the menu item is the owner's explicit ask.
Seed data for the VM: none (emulator only).
Done when: unit tests cover the version comparison, the feed parsing, the gating (window, idle, owner, signer, versionCode) with a fake clock, and the state text; on the emulator a debug build made device owner updates itself from a host-served feed to a build with a higher versionCode, comes back as HOME on the new version still device owner, and "Update now" from the menu does the same outside the window; a feed pointing at a differently signed APK is refused with `update: failed signer mismatch`.

### Release device owner from the menu                   status: tested-emulator (2026-12-05: released from the menu on a non-testOnly debug build, "kiosk: device owner released", no device owner in dumpsys, app relaunched as an ordinary app, adb uninstall worked and set-device-owner worked again)
Ask (owner): a way back that is not a factory reset. `dpm remove-active-admin` refuses for a release (non-testOnly) build, but the owner app may call `clearDeviceOwnerApp` on itself.
What should happen: a "Release device owner" item in the maintenance menu, shown only while the app is device owner, behind a confirmation page that says what it does ("The phone becomes an ordinary app: no HOME on boot, no self-update, lock screen back. Undo: `dpm set-device-owner` over adb while no account is on the phone."). On confirm the app first undoes what the system might leave behind (keyguard enabled, status bar enabled, lock-task allowlist empty, the three user restrictions cleared, the persistent HOME preference cleared), then calls `clearDeviceOwnerApp`, logs `kiosk: device owner released`, shows the notice and restarts itself. ADB_ENABLED is left as it is.
Touches: KioskPolicy (a `release(context)` counterpart of `applyIfDeviceOwner`), MaintenanceMenu (page CONFIRM_RELEASE), MainActivity, README "Escape hatches".
Must never: appear when not device owner; run without the confirmation page; touch the pairing or recordings.
Spoken result: none.
Confirmation needed: the confirmation page.
Done when: a unit test covers the undo list; on the emulator a device-owner debug build releases itself (`dumpsys device_policy` shows no device owner), restarts as an ordinary app, and `adb uninstall` then works; `set-device-owner` afterwards makes it owner again.

### Keep adb reachable for future visits                 status: tested-emulator (Android 14 emulator: no grant shows "not permitted" with the pm grant hint; after pm grant a restart sets adb_wifi_enabled back to 1 once the network is allowed; the pairing page opens Developer options via ACTION_APPLICATION_DEVELOPMENT_SETTINGS; not yet on the phone)
Ask (owner): adb must still work on the next visit, and ideally from home over the VPN, without touching the phone's settings.
What should happen: three things, two of them one-time adb commands on the visit and one in the app.
1. `adb shell settings put global adb_allowed_connection_time 0`: Android forgets an adb authorisation after 7 days without use; 0 turns that timeout off (the "Disable adb authorization timeout" developer option). The authorised keys then stay until the phone is reset.
2. `adb shell pm grant net.backslasher.shamash android.permission.WRITE_SECURE_SETTINGS`: a "development" permission that `pm grant` may give an app that declares it, and it survives reboots and updates. With it the app can set `adb_wifi_enabled`, which the device-owner API cannot (`setGlobalSetting` allows only a short list).
3. In the app, on every start: `adb_enabled=1` (device owner, already done) and, when it holds WRITE_SECURE_SETTINGS, `adb_wifi_enabled=1`, so wireless debugging is on again after every reboot instead of silently off. The maintenance menu gets a "Wireless debugging" item (owner 2026-12-05: "with a friendly screen"): it shows the state ("on" / "off" / "not permitted: run pm grant ... over adb"), a button "Turn on" that writes the setting, and a button "Open pairing page" that starts Android's own Wireless debugging screen (try the `com.android.settings.WIRELESS_DEBUGGING` intent / `Settings$WirelessDebuggingActivity`, fall back to `ACTION_APPLICATION_DEVELOPMENT_SETTINGS`), because only that page can show the one-time pairing code. The Status page repeats the state. Pair once on the visit (`adb pair`); later `adb mdns services` on the same Wi-Fi finds the phone and its port, `adb connect` reaches it. A later step may let the app find its own `_adb-tls-connect._tcp` port through NsdManager and report `ip:port` in the heartbeat, which would make adb over the VPN possible without a visit.
Touches: AndroidManifest (`WRITE_SECURE_SETTINGS` with `tools:ignore="ProtectedPermissions"`), KioskPolicy or a small `AdbKeeper`, Status rows, README provisioning steps and a "Visit checklist".
Must never: turn adb on for a phone that never had it (only re-asserts what the owner enabled); show anything on the grandfather's screen; fail the app start when the permission is missing.
Spoken result: none.
Confirmation needed: none.
Done when: a unit test covers the decision (permission held → setting written, else logged once); on the emulator `pm grant` then a restart leaves `settings get global adb_wifi_enabled` at 1 after `settings put global adb_wifi_enabled 0` and an app restart.

### Phone: show what is happening                       status: in use (0.1.28: owner's first-day feedback applied: the reply fills the screen and shrinks to fit instead of being cut at the two-thirds line, auto-scrolls with the audio when still too long; "working" is a yellow/orange pulse instead of the subtle amber sweep)
Ask (Hebrew, as he would say it): none; this is app behaviour, not a request.
What should happen: show the transcript and the reply text on screen when the PC sends them (the protocol already carries both), a microphone level meter while listening, and the hint "לחץ שוב כשסיימת" on the red screen. Partials stay off.
Touches: the phone app UI, link protocol (read only).
Must never: dim the screen; show partial words (the live model hallucinated Hebrew in the field test).
Spoken result: unchanged.
Confirmation needed: none.
Seed data for the VM: none; test on the phone against the PC service.
Done when: a link-mode turn shows his words and the reply on screen, the meter moves while he speaks, and the hint is visible on the red screen.
Owner note (2026-11-28): link mode lost the live words of the phone-only POC and that confused him.

### Regression harness for Office tools                 status: tested-vm
Ask (Hebrew, as he would say it): none; this is test tooling.
What should happen: the three items of the editing design note: (1) a direct tool-invocation harness on the VM (one tool, one JSON input, assert the exact result and the file/Office state, no model); (2) a scenario suite replaying the owner's phone session of 2026-11-28 as text turns, asserting tool sequences and end state, not wording; (3) the model version pinned and bumped deliberately.
Touches: the win11-office VM, `tools/winvm/`, the PC service.
Must never: run against his real PC or real documents; depend on model wording.
Spoken result: not applicable.
Confirmation needed: none.
Seed data for the VM: the seed documents from `tools/seed-docs/gen.py`, including the tracked-revisions docx.
Done when: `tools/winvm/scenarios/run.sh` restores win11-office, installs the build, runs the scenarios and prints pass/fail; a COM-level script suite calls each Office tool directly.

### PC updates itself on a machine that is off at night   status: tested-vm (0.1.34: missed-window idle rule, re-check while waiting; 0.1.35: 48 h hard rule with first-seen persisted; 0.1.37: a window slept through counts as missed, update state in the heartbeat and `update:` log lines shipped home, suite 23/23 on rc1; the real proof is still pending: his PC runs 0.1.34, which has neither the hard rule nor the sleep rule, so one restart or tray install is needed first, 2026-12-06)
Ask (owner): "is it fully unattended now?" Not the PC: the only install rule is the 03:00-05:00 window, and his PC is off then. The update loop also never re-checked while waiting, so it held 0.1.29 for days while 0.1.33 was out.
What should happen: the check still runs at start and every 6 h and downloads a newer version. A downloaded update is applied when either (a) the local time is in the window (as today), or (b) the window was missed and the PC is idle: missed = the service started after the end of the most recent window (so it was not running during it); idle = the service has been up 15 min, the last turn ended 30 min ago or more (or none), and no phone link is connected. A PC that runs through the night never counts as missed and keeps today's behaviour. (c) Hard rule (owner 2026-12-05: "48h we update whatever; a home visit is more annoying than disruption"): an update first seen 48 h ago or more is applied at the next moment no turn is in progress, whatever the window or idle state. First-seen time per version is persisted (`%LocalAppData%\Shamash\update-seen.json`) so daily power-offs do not reset it; `SHAMASH_UPDATE_HARD_MINUTES` (default 2880) overrides it for tests. Status text: `0.1.35 downloaded, pending 50 h, installing at the next quiet moment`. While waiting, the loop re-checks every 6 h (and on the home server's `check_update`) and switches to a newer download if one appears. The status text says what it waits for: `0.1.34 downloaded, waiting for the 03:00-05:00 window` or `0.1.34 downloaded, window missed, waiting for 30 min idle (last turn 12 min ago)`. `SHAMASH_UPDATE_IDLE_MINUTES` and `SHAMASH_UPDATE_WARMUP_MINUTES` override the two thresholds for tests. The home heartbeat already carries the update state text.
Note 2026-12-06: his PC does not shut down at night, it sleeps (heartbeat gaps 22:42→06:50 while uptimeSeconds kept counting), so "service started after the window end" never fired and 0.1.35/0.1.36 were held all morning. The rule now keys on being awake: missed = the service did not see itself awake inside the most recent completed window occurrence (a 60 s ticker records it, `ServiceStatus.LastAwakeWindowStart`), or started after that occurrence ended. Hold text: `window missed (PC off or asleep), ...`. The heartbeat now carries `update` and `pendingUpdate`, and `update:` log lines (holding, applying, available, downloaded, hard rule, check failed) are shipped to the home server.
Note 2026-12-07: first unattended PC update happened: 0.1.37 (installed by hand 13:15) applied 0.1.38 at 21:17 the same evening under the started-after-the-window rule, idle 5 h after the last turn. The sleep path itself (service alive across a slept-through window) is still unproven and needs a release while the service has run through a night. Observability gap seen: the `update: available/downloaded/applying` lines were lost because the service restarted before the log batch was shipped; flush the home upload queue before `ApplyUpdatesAndRestart` (done 2026-12-07).
Touches: `pc/Shamash.Pc.Core/UpdateService.cs`, `ServiceStatus` (idle signals: LastTurnAt, phone link connected, service start time), a new pure `UpdateRule` next to `UpdateWindow` (unit-tested), `pc/README.md` "self-update".
Must never: apply during a turn or while a phone is connected; apply twice; flap between versions.
Spoken result: none. The restart takes 10-20 s; a button press in that gap gets today's "אין חיבור" and a retry works.
Confirmation needed: none.
Seed data for the VM: none.
Done when: unit tests cover the rule with a fake clock (in window → apply; started before the window, now after it → wait for the next window; started after the window, idle 30 min, no phone → apply; phone connected → wait; turn 10 min ago → wait; up 5 min → wait); on the VM, with the thresholds shortened by the env vars, a service installed from one published release applies the next published release by itself outside the window, and the log says why.

### Phone: wireless debugging back after every boot      status: tested-emulator (0.1.36: WifiWatcher re-asserts adb_wifi_enabled on Wi-Fi connect; emulator airplane-mode toggle left the setting at 1 with "adb: wireless debugging turned on (wifi connected)")
Ask (owner): adb over Wi-Fi without touching the phone.
What should happen: `AdbKeeper.ensureOn` runs at start (as now) and again whenever Wi-Fi becomes connected (ConnectivityManager network callback with TRANSPORT_WIFI, registered for the app's lifetime), with the 1.5 s re-check; at boot the app starts before Wi-Fi is up and Android reverts the setting while there is no Wi-Fi. Log `adb: wireless debugging turned on (wifi connected)`.
Touches: `kiosk/AdbKeeper.kt`, MainActivity or a small lifecycle-bound helper.
Must never: loop (at most one write per connectivity event); show anything on his screen.
Done when: a unit test covers "write on connect, not again while on"; on the emulator, toggling airplane mode off (`cmd connectivity airplane-mode enable|disable`) with the setting at 0 leaves `adb_wifi_enabled` at 1.

### Phone: the "updated by your device owner" notification   status: tested-emulator (2026-12-07: dismissed by a notification listener after a device-owner self-update, grant needs one adb command at a visit; not yet on the phone)
Ask: none; after every night update Android posts a notification "Shamash updated by your device owner". Harmless, but it is a thing on his screen he did not ask for.
What should happen: the app dismisses it by itself right after the update.
Findings (2026-12-07, AOSP android16-release source plus the API 34 emulator):
- Who posts it: the system (`pkg=android`, uid 1000), `PackageInstallerSession.sendOnPackageInstalled`, id `NOTE_PACKAGE_STATE` (21), tag = the updated package name, channel `DEVICE_ADMIN_ALERTS` ("Alerts from your IT admin", not blockable: `mBlockableSystem=false`), title = app label, text from DPM resource `PACKAGE_UPDATED_BY_DO`. Condition: the install session's installer is the device owner or an affiliated profile owner (`canSilentlyInstallPackage`), the install succeeded. No SessionParams option, flag, installer or install-reason setting avoids it (`setRequireUserAction`, `setInstallReason`, update ownership do not enter into it).
- Not usable: lock task features and the status bar (the notification is still posted; lockTask=false anyway); DPM has no API to block another package's or a system channel, user restrictions and `setApplicationRestrictions` do not touch it, `NotificationManager.setNotificationPolicy` is DND only. `DevicePolicyResourcesManager.setStrings` could only change the text, not remove the notification.
- Works: a `NotificationListenerService` (`update/UpdateNoticeCleaner`) that calls `cancelNotification` for exactly `android`/21/own package, on connect and on post. Notification access must be granted by `adb shell cmd notification allow_listener <component>`: that works, survives a reboot and a device-owner self-update (tested), and is one line in the README visit checklist. The app cannot grant it to itself: `Settings.Secure enabled_notification_listeners` written with WRITE_SECURE_SETTINGS is ignored on Android 14+ (tested, also after a reboot), `NotificationManager.setNotificationListenerAccessGranted` is signature-only, and a device owner has no API for it (`setSecureSetting` allows only a short list).
- Without the grant nothing breaks; the app logs `notice: no notification access ...` at start.
Touches: `update/UpdateNoticeCleaner.kt`, AndroidManifest service, MainActivity (log), README "Keeping adb for later visits" and the visit checklist.
Done when: unit test for the matcher passes; on the emulator, with the listener allowed, a device-owner self-update leaves no `id=21 tag=net.backslasher.shamash` record in `dumpsys notification`, and the log shows `notice: dismissed`. Still to do on the phone: run the allow_listener command at the next visit and watch one night update. The notification is visible for about a second after the restart.

### Dial home: telemetry, turn records and logs         status: tested-vm (turns, logs and missing features seen on the Athena server; hold and check_update steering not yet exercised)
Ask (Hebrew, as he would say it): none; this is the owner's view of the deployment.
What should happen: the PC registers with the owner's home server once (enrolment token, its own P-256 key), then sends a signed heartbeat every few minutes (version, health, turns and tokens today, last error) and uploads each finished turn record and the interesting log lines. The server keeps a year and shows a small web page per client: heartbeats, turns (transcript, reply, tool calls, usage), logs, and the list of requests the agent could not fulfil. The heartbeat reply can hold updates or ask for an immediate update check.
Touches: `home/` (FastAPI + SQLite, image on GHCR), the fort compose stack on Athena, `HomeLink.cs`, `HomeUpload.cs`, the tray Status window.
Must never: send his email address or file contents beyond what a turn record already holds; accept unsigned requests; expose the web UI without the household client certificate.
Spoken result: none.
Confirmation needed: none.
Seed data for the VM: none; the VM registers as its own client.
Done when: the client page on the home server shows the VM's heartbeats, a turn with its tool calls, log lines, and a `report_missing_feature` request; a hold set in the UI stops the VM's update checks.
Owner decisions (2026-11-28): no Home Assistant monitoring, small web UI, transcript upload is fine, retention one year, registration by uploading the PC's own public key instead of mTLS.
Note (2026-12-07): test machines. The Athena UI listed ~9 test registrations (Windows VM, dev runs) next to the one real PC, and their turns and `report_missing_feature` requests polluted the index, client pages and /missing-features. Clients now carry `is_test` (server column, set by `test: true` in `/api/register` or any heartbeat, never cleared by the API; the UI button "Mark as test machine" / "Unmark" is the only way back). The UI hides test machines, their phones, turns and requests unless `?test=1`; a test machine's own page stays reachable by URL with a "test machine" badge. The PC sets it with `homeTest` / `SHAMASH_HOME_TEST=1`; `tools/pc-config.py --test` (used by `tools/winvm/deploy.sh`) makes the VM one. Existing registrations were marked by hand in the live DB.

### Escape hatches: missing feature, look at the screen, generic windows   status: tested-vm
Ask (Hebrew, as he would say it): "תדפיס לי את המכתב" (no print tool yet); "נפתח לי פה משהו על המסך ואני לא יודע מה זה"; "תסגור את זה".
Also phrased as: "מה זה החלון הזה?", "על מה ללחוץ?", "תוציא אותי מפה".
What should happen: (1) a request no tool covers is recorded with `report_missing_feature` (local JSONL, visible on the home server's missing-features page) and he hears that this is not possible yet and was noted; (2) when he describes something on the screen he does not understand, or a tool fails for no clear reason, the agent takes a screenshot (`look_at_screen`, an image the model sees, about 1200 tokens) and reads the window's controls (`describe_window`) and tells him plainly what is there; (3) to get out, the agent prefers closing the window (`close_window`) or Cancel/No over Accept, and can press Escape or Enter and click a named button (`click_control`) through UI Automation.
Touches: the whole desktop (read), any window (close, click); never Word/Outlook content, which have their own tools.
Must never: type free text; click a button that agrees, consents, buys, deletes or sends without his clear yes; run programs; close Explorer or itself.
Spoken result: "זה חלון של ... שנפתח; אפשר לסגור אותו, לסגור?" / "את זה אני עוד לא יודע לעשות, רשמתי את הבקשה".
Confirmation needed: before any click other than close, cancel or no.
Seed data for the VM: none; the scenario opens Windows Settings (and Copilot if the VM has it) as the "accidental" window.
Done when: the VM scenarios pass: a print request records a missing feature; an accidentally opened Settings or Copilot window is described from a screenshot and closed on request; a Notepad unsaved-changes prompt is read back and answered.
Owner test case (2026-11-28): he opened Copilot by accident, it showed a consent dialog, and he did not know what it was or what to click.

<!-- Add tasks below. Printing, calendar, reading a PDF aloud, summarising a long document, dictating a letter, renaming files, finding a photo... -->

### Warn when the phone stops charging                  status: tested-emulator (banner, one spoken warning, heartbeat not-charging; real phone pending)
Ask (Hebrew, as he would say it): none; this is a background guard, not a request.
Also phrased as: (the owner asks the PC) "is the phone charging?"
What should happen: the app watches the battery state; if the phone is unplugged for more than N minutes (say 3) while the assistant is deployed, it shows a large on-screen banner in Hebrew ("הטלפון לא בטעינה, בדוק את הכבל") and says it once aloud; it reports charging state and battery level to the PC in the link hello/heartbeat so the owner can see it in the service log or Status window. Clears itself when power returns.
Touches: phone BatteryManager, link protocol (status fields), PC status window.
Must never: nag repeatedly (one spoken warning per outage, banner stays), never dim or sleep the screen as a "saving" measure.
Spoken result: one Hebrew sentence when charging stops; nothing when it resumes (banner disappears).
Confirmation needed: none.
Seed data for the VM: none; test by unplugging the phone.
Done when: unplugging the phone for N minutes produces the banner and one spoken warning, and the PC log shows "phone not charging, 71%".
Owner notes (2026-11-28): the Pixel 7 Pro's USB-C port grips weakly and cables slide out; first mitigation is hardware (Qi wireless stand or a cradle that clamps the cable), this task is the software backstop.
Field event (2026-12-06): the phone is on a Qi wireless charger; it lost contact with the pad (moved or misaligned) after the 2026-12-05 visit and ran flat overnight (100 % at 20:00, 1 % at 07:21) and was dead until a human put it back on the charger and booted it (a flat Pixel does not boot by itself when plugged in). Whether the warning fired is unknown; the server keeps no phone heartbeat history, only the latest row.
Hardware idea (owner 2026-12-06): 3D-print a "throne", a cradle that holds the phone and the wireless charger together so the phone always sits aligned on the coil and cannot be nudged off. Needs physical testing with the real phone and pad; not a software task.

### Pair the phone with the PC, find it through the home server   status: tested-emulator (QR from the real PC dialog scanned through the emulator camera, paired on Athena, turn over wss)
Ask (Hebrew, as he would say it): none; the owner does this once at setup.
Also phrased as: (owner) "the phone must find the PC at his house even when its IP changes."
What should happen: the PC listens over `wss://` with a self-signed certificate it generates on first run and a link token; it reports its LAN addresses, port, certificate fingerprint and token in every home heartbeat (docs/home-protocol.md "Pairing"). The owner opens "Pair phone…" in the PC tray menu, which asks the home server for a one-time code and shows a QR code; on the phone the three-finger hold opens the maintenance menu, "Pair with PC" scans the QR, the phone registers with the home server with its own key and from then on reads the PC's current link record from the server (at start, every 10 min, after a failed connection), caching the last one. The release APK carries no PC address and no secret. Owner decisions (2026-11-28): relay through the home server rather than trusting a scanned IP; one PC in his house, but pairing is per PC (the QR names it) so more would work.
Touches: PC link server (TLS, token), PC tray (QR dialog), home server (pairings, phones, relay endpoints, UI), phone (home client with signing, QR scanner, wss with pinned certificate, HomeSync heartbeat with battery), test client and scenario suite (wss + token).
Must never: accept plain `ws://` or a hello without the right token; make a turn wait on the home server (cached record, hard fail otherwise); ship a PC address or token inside the APK.
Spoken result: none. When unpaired the phone shows "הטלפון לא מחובר למחשב" and the button does nothing else.
Confirmation needed: none (the owner is present).
Seed data for the VM: none; the VM's config.json carries a fixed `linkToken` from `.env` so `tools/pclink/client.sh` can connect with `--insecure`.
Done when: the scenario suite passes over wss with the token; a wrong token is refused; the VM's heartbeat shows the link record on the Athena UI; the phone, paired by QR, completes a turn against the VM and keeps working after the VM's address changes.
Status 2026-11-28 evening: PC 0.1.26 on the VM listens on HTTPS with its generated certificate, refuses a wrong token (`link: bad token from <peer>; closing`), the suite runs over wss; Athena runs the server with the pairings/phones schema and holds the VM's link record (address, port, fingerprint); the pairing endpoints were exercised against a local server (code issue, single use, wrong code 403, phone bound to the PC, cross-kind ids 403). Left: the owner pairs the real phone (release build) and completes a turn.
Emulator run 2026-11-28 night (`tools/emu`): manual-code pairing against a local home server seeded with the VM's link record, then one turn over wss accepted by the VM (hello with battery, empty transcript from the silent mic, done in ~6 s), Refresh/Status show the PC, Restart app and Unpair work. Emulator networking needs port forwarding to the host (see tools/emu/README.md). Later the same night: `tools/winvm/harness/pair-dialog.ps1` opened the VM's tray "Pair phone…" dialog, its screenshot became the emulator's virtual-scene poster (`EMU_POSTER`), the app's scanner decoded it in about a second and paired against the live Athena server (an expired 12-minute-old code was correctly refused first), then a turn over wss was accepted by the VM; `tools/emu/three-finger.sh` opened the menu at ~5 s of a real three-pointer hold.

### Phone maintenance menu                                status: tested-emulator (real three-finger 5 s hold synthesised on the touchscreen; a single tap does not open it)
Ask (Hebrew, as he would say it): none; owner-facing.
Also phrased as: (owner) "a proper menu on the three-finger hold with maintenance options, and an easy way to change Wi-Fi, e.g. the settings drawer."
What should happen: the existing three-finger 5 s hold opens a full-screen menu instead of only leaving lock task: Wi-Fi & internet (the Android internet panel, fallback Wi-Fi settings), Pair with PC, Refresh PC address, Status (version, paired PC, addresses, pin prefix, record age, last home contact, battery, device-owner and lock-task flags), Test speaker, Check for updates (Obtainium), Android settings, Unpair, Leave kiosk (when lock task is active), Restart app, Close. Destructive items confirm first.
Touches: phone UI, KioskPolicy (CAMERA grant; `com.android.settings` in the lock-task allowlist when lockTask is on).
Must never: open from an ordinary tap; change anything the grandfather sees on the main screen.
Spoken result: none.
Confirmation needed: Unpair and Leave kiosk confirm on screen.
Seed data for the VM: none; phone only.
Done when: the owner can join a new Wi-Fi and re-pair the phone from the menu without a computer.

## Findings from the saba inventory (2026-11-27)

These are facts about the target environment; none of the files themselves are in this repo or in the public VM snapshots.

- Source: `~/projects/saba` holds rclone listings of three Google Drive roots (D:, Desktop, Documents) taken 2026-11-12, a partial mirror, `inventory/index.csv` (6,892 documents with LLM category, summary and canonical path), `dedup.json`, and an unapplied consolidation plan for D: (round one: dedup into a Drive quarantine folder; round two: a new folder structure). Its Python tools (python-docx, olefile, striprtf, pypdf, LibreOffice for .doc) are reusable for text extraction.
- Scale: `find_duplicates` is sized for the live Desktop and Documents, not for D:. Default document roots should be Desktop and Documents; the D: archive should be reachable only through the Windows Search index or the saba `index.csv` canonical paths, never walked by search, and `find_duplicates` must refuse roots above a file-count threshold.
- Formats: `read_document` cannot read .doc or .rtf today, which are 11,770 of his files. Needed: a .doc reader (Word COM on his PC since Office 2016 is present, with a library fallback) and an .rtf reader; skip `~$` lock files everywhere; PDFs without a text layer need OCR (FineReader is installed) or are reported as "scan, no text".
- Dedup overlap: the saba plan already defines canonical paths and a quarantine policy for D:; Shamash's organise tools must not run on D: until that plan is applied, and should reuse its canonical ordering (live Desktop > Data/Documents/<topic> > Data/Desktop > Copy/OLD/salad paths) when it does.
- Shortcuts: Desktop .lnk files point into D:\Old D; moving targets breaks them (the saba plan tracks this in shortcuts.md).
- Office 2016 means classic Outlook and Word COM exist on his PC, so "Close a document" and email are feasible there; the VM still needs an Office to test them (his Office 2016 installer and key, if the licence allows a second install, is the cheapest route).
- Windows Search on his PC: confirm that D: is in the indexed locations and that the Office filters are present (Office 2016 ships them).

## Suggested order

0. The PC-side tool loop itself: Claude calling tools from the conversation turn, with a spoken confirmation step and a plain on-screen list for plans (prerequisite for everything below).
1. Find a document (Windows Search + document reader): the foundation every other task reuses.
2. Open a file in its program, and Show a file in Explorer: trivial, make "find" immediately useful.
3. Is a document open? and Bring a document to the front: small, window enumeration shared between them.
4. Deduplicate a folder (first slice of Organise): clean spoken summary, moves only.
5. Translate a document (OpenXML, no Word needed).
6. Close a document: waits for the Office edition answer (Word automation).
7. Sort the salad folders piecemeal (sort_folder_* tools): built, VM test pending.
8. Email: last, after the mail client is known.
9. Phone feedback (show transcript, level meter, hint).
10. Regression harness for Office tools (before any editing tool).
10a. Dial home (telemetry, turns, logs, update hold) and the escape hatches (missing feature, screenshot, generic windows): built, VM verification pending.
11. Describe the open document and Undo the last edit (foundation).
12. Small edits: Track changes on/off, Paragraph spacing, Add a footnote, Insert a special character.
13. Review the suggested changes (the most valuable for an academic, after the harness matured).
14. Copy a paragraph from another document.
15. Insert a picture.

# Inbox
<!-- drop raw ideas here; they get expanded into the Tasks section -->

- 2026-12-20 (owner, from the visit) **Outlook reading pane flipped to light.** He keeps Outlook in dark mode (easier on his eyes) but clicked the sun icon above a message, which turned the mail body back to black on white while the rest of Outlook stayed dark. Wanted: reproduce it on the VM and know the fix (spoken "make the mail dark again" or a tool that resets it). To check: which Outlook he actually runs (the sun/moon "switch background" toggle is a Microsoft 365 / Outlook 2019+ dark-mode feature, the environment table says Office 2016), whether the toggle is per message or sticky, and where it is stored (registry or the mailbox's roaming settings) so a tool can flip it back.
- 2026-12-20 (owner, from the visit) **PDF colours in Acrobat Reader.** His Reader is set to yellow text on black (Preferences > Accessibility > Replace document colors, custom colours). Some PDFs override it: coloured text stays coloured (unreadable on black) or the page stays black on white. Wanted: understand which PDFs escape (coloured text and line art when "only change the color of black text or line art" is on; scanned pages are images, which no recolouring touches; pages with a white filled rectangle as background) and what Shamash can do: check his exact Reader settings, offer a high-contrast re-render of a PDF (e.g. rasterise and invert, or recolour text with a PDF library) opened as a new file, or read it aloud instead.
