<p align="center">
  <b>English</b>
  &nbsp;·&nbsp;
  <a href="README.zh-CN.md">简体中文</a>
  &nbsp;·&nbsp;
  <a href="https://huiyi.cturing.cn/?lang=en">🌐 Website</a>
</p>

<p align="center">
  <img src="assets/icon.svg" width="112" alt="HuiYi">
</p>

<h1 align="center">HuiYi (会译)</h1>

<p align="center">
  <b>Free, open-source, local-first AI meeting assistant for macOS, Windows &amp; Android.</b><br>
  Driver-free system audio + mic capture, real-time bilingual captions, local speaker diarization,<br>
  AI meeting notes &amp; Q&amp;A, push-to-talk simultaneous interpretation, and free E2EE cloud sync.
</p>

<p align="center">
  <a href="https://huiyi.cturing.cn/?lang=en"><b>🌐 Official Website</b></a>
  &nbsp;·&nbsp;
  <a href="https://github.com/LingyiChen-AI/huiyi/releases/latest/download/HuiYi-mac-arm64.dmg"><b>⬇ macOS (Apple Silicon)</b></a>
  (<a href="https://github.com/LingyiChen-AI/huiyi/releases/latest/download/HuiYi-mac-x64.dmg">Intel</a>)
  &nbsp;·&nbsp;
  <a href="https://github.com/LingyiChen-AI/huiyi/releases/latest/download/HuiYi-Setup.exe"><b>⬇ Windows</b></a>
  &nbsp;·&nbsp;
  <a href="https://github.com/LingyiChen-AI/huiyi/releases/latest/download/HuiYi-Android-arm64.apk"><b>⬇ Android</b></a>
  &nbsp;·&nbsp;
  <a href="https://github.com/LingyiChen-AI/huiyi/releases">All Releases</a>
</p>

<p align="center">
  macOS 14.2+ (Apple Silicon &amp; Intel) · Windows 10/11 · Android 8.0+ · Apache-2.0 · Zero Subscriptions · No Meeting Bots
</p>

<p align="center">
  <img src="docs/images/mac-main.png" alt="HuiYi macOS workspace: AI meeting notes, timeline, action items, AI Q&amp;A, and folder organization">
</p>

---

## Why HuiYi?

Most AI meeting assistants join your calls as an awkward bot, lock basic features behind $20/mo subscriptions, or upload raw meeting audio to third-party servers. On macOS, listening to system audio also typically requires configuring virtual audio drivers first.

**HuiYi** runs speech recognition and speaker separation locally by default, captures system audio directly without bots or plugins, lets you bring your own AI API key (or 100% local Ollama), and syncs across **macOS, Windows, and Android** using your own WebDAV or S3-compatible storage.

You can pause during a meeting. Speech already captured is kept in the transcript, and speech after resuming starts a new segment. While listening, **Keep screen awake during meetings** stays on by default across Windows, macOS, and Android (toggleable in Settings), and all three platforms let you independently adjust live transcript/notes text size (`Aa`) and saved meeting reading text size (80%–200%).

| Capability | What HuiYi Does |
| --- | --- |
| 🎧 **Driver-Free Capture** | Captures Zoom, Microsoft Teams, Google Meet, Feishu, DingTalk, browsers, and videos alongside your microphone with echo cancellation — via **Core Audio Process Tap** on macOS 14.2+ and **WASAPI loopback** on Windows. Zero virtual drivers needed to listen. |
| 🌍 **Local Offline or Remote ASR** | Runs **sherpa-onnx** locally: **SenseVoice** (ultra-fast ZH/EN/JA/KO/YUE) or hot-swappable **Whisper Base / Small** (~99 languages) with tunable CPU threads (1–8). Prefer not to download a 240 MB+ model? Switch to lightweight **Remote ASR** (Groq, OpenAI, SiliconFlow, etc. — only ~1.8 MB Silero VAD needed) or run local live transcription with cloud post-refinement. All three platforms (Windows, macOS, and Android) also support **Soniox** for live transcription and whole-file imports. |
| 👥 **Local Speaker Diarization & Voiceprints** | Local **3D-Speaker CAM++** separates speakers live and refines post-meeting. Enroll recurring speakers in a **cross-meeting voiceprint library** (stores embedding vectors only, never raw audio) synced encrypted across devices, with one-click anonymous export mode. |
| 🗣️ **Push-to-Talk Simultaneous Interpretation** | Hold **Right Option** on macOS (routes through free open-source **BlackHole 2ch** with automatic mic switching) or **Right Ctrl** on Windows (**VB-CABLE**) to speak in your native language and broadcast translated speech back into the call. On macOS, you can also type in the live panel to speak translated TTS, and optionally enable cross-lingual voice cloning. |
| 💬 **AI Meeting Notes, Q&amp;A &amp; Global Todos** | 16 built-in note templates (on Windows, new or copied templates can customize sections and place them under each topic or at the meeting end), single-session &amp; cross-meeting folder **AI Q&amp;A** with timestamp citations, **Global Todo Center** with `.ics` calendar export and per-meeting opt-in and bulk completion on Windows, starred transcript lines, personal scratchpad, and mid-meeting screenshot/photo multimodal OCR. |
| 📁 **Workflow &amp; Multi-Format Exports** | Resume interrupted meetings in place, multi-select merge related sessions into one unified summary, auto-export a group’s Markdown (`Title_YYYY-MM-DD.md`) to a local folder for **Obsidian / Logseq** (on Windows, choose **Notes**, **Clean copy** and/or **Transcript**; multiple choices go into `Notes/`, `Cleaned/` and `Transcript/` subfolders), and export Word (`.docx`), Markdown, standalone HTML, TXT, and bilingual `.srt` / `.vtt` subtitles. HTML switches between notes, cleaned text and transcript offline and prints every available view. Choose **with images** to embed available screenshots and photos. |
| 🧹 **Clean Copy (整理稿)** | A third tab between notes and transcript: the AI removes filler words and stutters and fixes broken sentences, paragraph by speaker with timestamps you can click to replay. Numbers, names and conclusions are never changed (a paragraph whose numbers changed keeps the original words), and doubtful words are flagged for you to check against the transcript. Export the clean copy as Markdown through **Export Markdown…** on Windows, or as **Clean copy (plain text)**. |
| 🎧 **Optional Local-Only Audio Replay** | Off by default and never synced to the cloud. When enabled, stores compressed local audio with configurable retention so you can click a transcript sentence to replay the original voice. The recording keeps its timing even if live recognition falls behind. On Windows, the optional native library reduces loudspeaker echo in new two-track recordings. |
| ☁️ **Free Tri-Platform E2EE Sync (BYOS)** | Zero official servers and zero fees. Sync completed meetings, folders, todo checkmarks, glossaries, templates, and voiceprint vectors across **macOS, Windows, and Android** via your own WebDAV (Nextcloud, NAS, Nutstore) or S3-compatible bucket (Cloudflare R2 10 GB free, MinIO, AWS S3, Aliyun OSS, Tencent COS) with optional **AES-256-GCM** end-to-end encryption and 6-digit PIN QR pairing to Android. |
| 🌐 **5-Language UI** | Built-in **English**, **Simplified Chinese**, **Traditional Chinese**, **Japanese**, and **Korean** UI (follows system language by default; switchable in `Settings › General`). |

Merging meetings across Windows, macOS, and Android also joins their local recordings on the original timeline. If any meeting lacks a local recording or the gaps add up to more than two hours, the merged record has no audio. Select **Keep original meetings and recordings** to keep the source records as well.

---

**Todo Center on Windows:** Older meetings are excluded by default. To change several at once, hold Ctrl or Shift to select them, then right-click any selected meeting and choose **Add to Todo Center** or **Remove from Todo Center**. If a save fails, the meeting records window lists the meetings you can retry. Adding or removing a meeting keeps its notes and leaves the default for new meetings unchanged. The badge, list, and calendar export only include meetings that are in Todo Center and not archived.

On Windows, use the meeting record’s **Export** menu to open a local recording, show it in its folder, or save a copy. To play the recording from a particular sentence, click the timestamp or play icon next to it in the transcript.

**Titles and filenames (Windows):** A title you type stays as written, including any date; HuiYi no longer adds a date. Until you name a meeting, it uses the AI notes title, or an imported file’s name before notes; with neither, it shows **Untitled meeting** (localized). Start date and time appear separately in the list and details. Suggested names for recordings, group auto-exports and single-file manual exports use `Title_YYYY-MM-DD.ext`, based on the local start date. When HuiYi assigns file names automatically, it adds ` (2)` or the next available number to avoid a clash.

When AI notes first name a meeting, HuiYi renames its single default-named recording to the notes title and local start date, for example `Project review_2026-12-07.m4a`. It skips manually titled meetings, multiple recordings and recordings already named by title, and retries once on Windows if the file is busy. A manual title change can rename a single recording whose filename still matches the previous title; original and custom filenames are kept. Resuming keeps the earlier recording and saves new audio as `audio.wav`, numbered if needed. Recordings imported from Delive follow the same rule. Older recordings are not renamed automatically; preview with `huiyi-cli rename-audio --data-dir <data-directory>`, then back up, quit HuiYi and add `--apply` (use `--rollback <map>` to undo). The tool renames files only, skips multiple or already-titled recordings, and uses the title HuiYi currently shows (notes title, or the untitled placeholder).

**Meeting export (Windows):** In the meeting’s **Export** menu, select Word, Markdown, or TXT, then choose **Notes**, **Clean copy**, and/or **Transcript**. Only the current tab is selected by default, if its draft is available. To export several drafts separately, choose one folder; each file is named `Meeting title-Draft name.ext`. Select **Combine into one file** to save them together in that order. This option starts unchecked each time and needs at least two drafts. Exports include only the selected drafts, without personal notes or screenshots. Missing or out-of-date drafts can be opened from the picker; exporting never generates content or calls AI. HuiYi rechecks the selection before writing and preserves existing files. The **Clean copy (plain text)** shortcut is still available.

Word, Markdown, HTML and TXT exports omit the built-in **Names & terminology** proofreading section. It remains available in HuiYi; names in the notes, task owners and speaker labels still export normally. If notes contain only proofreading terms, there is no notes draft to export, and auto-export keeps the previous file.

**Group auto-export (Windows):** In a custom group’s **⋯** menu choose **Group auto-export…**, pick a folder and tick **Notes**, **Clean copy** and/or **Transcript** (new bindings start with **Notes** only). One draft goes in the folder; two or more go in `Notes`, `Cleaned` and `Transcript` subfolders. The dialog previews paths and warns that **Transcript** includes the full conversation and translations, so check who can access the folder. Untick all to **Turn off auto-export**; existing files stay. **Ungrouped** has no auto-export setting. Moving a meeting to another bound group uses that group’s binding; moving to **Ungrouped** or turning it off stops future exports and keeps old files.

Auto-export writes when an ended meeting’s selected draft is saved: **Transcript** on saved transcript (including a media import saved to the group), **Notes** on final notes, **Clean copy** on create or regeneration. If auto-export fails after a media import, the meeting remains in the library. Updating the transcript refreshes only **Transcript**, not stale notes or clean copy. Each draft writes separately, so one failure (missing folder, locked or read-only) leaves the others intact. Retry a failed draft from that meeting’s **Export** menu under **Retry auto-export: …**. Changing folders or turning auto-export off never deletes old files. Files from earlier versions, including the old combined Markdown, are untouched and not reused; an old binding now exports only **Notes** by default. HuiYi does not overwrite files it did not write or files you edited, and re-exporting a draft replaces or renames only its own earlier file for that meeting and draft.

**Templates (Windows):** Built-in templates are read-only; **Copy to my templates** or **＋ New blank template** creates an editable one. **Notes structure** controls the whole-meeting **Summary** and **Topic timeline**; **Names & terminology** has its own switch. Sections sit under **Under each topic** or **At the end of the meeting**; add, reorder, edit or delete them, set **With owners** and **With due dates**, or use **Move to meeting end** or **Move under each topic**. Empty groups show a hint.

Turning **Topic timeline** off keeps topic sections: they appear in original order before meeting-wide sections at the meeting end and return under each topic when turned back on. While off, notes cover the whole meeting and new topic sections cannot be added. With the timeline on, each topic starts with a one-sentence overview and up to four timestamped, evidence-backed discussion points, followed by any custom sections. The whole-meeting summary can be turned off independently. Existing templates keep their original placement: copied stock templates place sections at the meeting end, a copy of **Project delivery** keeps them under each topic, and older custom templates keep their saved timeline behavior. New notes no longer generate built-in fishbone diagrams. Custom sections such as **Cause analysis** still work, and saved diagrams remain visible and exportable.

**Regenerate notes (Windows):** The new draft uses the current transcript. For long meetings, HuiYi restores omitted citations when the same verified item or discussion point can be identified, and asks again when a fact is missing or the evidence does not match. It reuses earlier discussion only when its source lines still match. If generation or saving fails, the records window keeps the old draft, shows when it was saved, and offers **Retry**.

**Correct with glossary (Windows):** In a finished meeting’s **Transcript** tab, review mishearings explicitly listed in its effective glossary. Select a group, then expand it to exclude individual occurrences. **Apply selection** edits only this transcript; no recording or AI is used. Existing translations are marked as not updated. Previous notes and clean drafts remain visible; regenerate them separately if needed. **Undo correction** is available while the transcript still matches the last batch and does not use your transcription backup. With sync enabled, correction is preview-only. If you enable sync later, corrected meetings with old drafts still awaiting updates are skipped, leaving both copies intact. After you undo a synced correction, sync keeps the other device’s title, stars on matching lines, and newer drafts. Drafts written from different words remain visible and are marked out of date until regenerated. If the other device edited the transcript, the usual conflict rules apply. Existing exported copies are not recalled.

**Fix one word (Windows):** select misheard words in the transcript or clean copy, right-click and choose **Correct**. When the other draft has exactly one matching place it is changed too by default; otherwise pick the place, or change this draft only. Confirmed speaker names that sound alike are offered as suggestions. Adding to the glossary is a separate tick (the meeting’s project first); it can be retried if saving fails, and the correction can be undone. Flagged words in the clean copy open the same card with replay, the original sentence and **Keep the word**. Replacing a word across the whole meeting is a separate action that keeps translations and marks them out of date.

**Search (Windows):** the box above the meeting list searches all meetings when you press Enter or the button, in titles, notes, clean copies and transcripts including translations, and each hit says which draft matched. **Ctrl+F** finds only in the draft on show; **Ctrl+Shift+F** carries the words to the library search; **Esc** closes find first.

The **Translate subtitles** switch at the bottom of meeting records and of the live panel is the same saved setting as the tray menu item, and starting a meeting does not reset it. The speaker button on the live panel renames, merges and saves voiceprints for the current meeting; matching names are never merged automatically.

On Windows, the merged recording inherits the last source recording’s modification time. If AAC is unavailable, HuiYi saves WAV. If stitching fails, HuiYi keeps the original meetings and recordings.

### Speech recognition on Windows

Choose separate models for live meetings and file transcription. The first-run local model is SenseVoice; the downloadable local Qwen model is Qwen3-ASR 0.6B. Local Qwen3-ASR 1.7B has been retired from the standard model list: it is no longer downloadable, listed in the first-run wizard, or used for live recognition or automatic fallback. Self-hosted services and company APIs with a model of the same name are unaffected. A fully installed copy on this PC is still selectable for file import and re-transcription and stays listed in Settings so you can delete it. Upgrading does not remove any files. If your live choice is local 1.7B, whether installed or not, or your transcription choice is local 1.7B and its files are missing or incomplete, HuiYi keeps your settings and recommends switching to an installed 0.6B or downloading it. It does not download anything or switch to a cloud service automatically. File import can use an existing legacy remote service without setting it up again, but it is only an option and is no longer preselected when the default transcription model is unavailable. Audio is sent to the selected service only after import confirmation.

The Windows import window asks for one source first: 选择本地文件, or dragging a file onto the dashed area. Dropping only fills the file row below — nothing is transcribed until 开始转录. That row can be changed (更换) or removed (移除); a pasted video link is parsed with 解析 or Enter into the same row, and replaces the source only when it parses. Below it, choose the group and the transcription model side by side. The group decides which project glossary applies, and the line under it says 项目 + 全局, 仅全局词库 or 词库已关闭 with the number of terms this import will actually use; a same-named term or a conflicting misheard spelling follows the project. Terms apply during transcription, so changing the group after 开始转录 has started does not change that run. The two switches below are the import's own, left label and right switch: 加入待办中心 (off at first) and 保留本地音频副本，供逐字稿回听 (on). Each successful import remembers both separately from the home page's 开始收听 switch, and a cancelled or failed import changes neither. 取消 and the single 开始转录 sit at the bottom. If the chosen group is deleted before the meeting is written, the window asks for another group and saves nothing. A failed local-audio copy keeps the meeting and says lines cannot be replayed; a failed preference write puts both switches back to what a restart will show and says next time's choices were not saved, keeping the meeting. The group chosen here is written with the meeting, so it appears under that group afterwards; without one it stays in 未分组.

Cloud recognition waits 30 seconds per request by default, with settings from 15 to 60 seconds. A timed-out clip is not sent again. When the microphone may be picking up computer playback, echo checks prefer an installed local model and may make an additional cloud request if no local model is available. If automatic fallback is enabled, a local fallback model loads only after a cloud recognition request fails. Replacing a key removes the old one from the system key store only after settings are saved and no configuration still references it.

**Qwen3-ASR + ForcedAligner (self-hosted)** is a separate optional backend that coexists with the others, including the OpenAI-compatible self-hosted slot. It talks to your own Qwen3-ASR + ForcedAligner service, which returns the whole transcript and each segment’s start and end in one request. The address may be the service root, exactly `/v1`, or the full endpoint; all resolve to `/v1/audio/transcriptions-with-timestamps`, while any other path such as `/typo/v1` is refused. This is not the standard OpenAI path: a plain OpenAI-compatible server still uses `/v1/audio/transcriptions`, so the two slots never share an address. Plain http is accepted only on your own network, and an address with credentials, a query or a fragment is refused. The model defaults to `Qwen3-ASR-1.7B` and is editable. A key is optional: the service may be reached anonymously, and a key you do save is bound to the resolved endpoint, so changing the address never sends the old key to a new host. Leaving the language empty or on auto sends `Chinese`, the service default, instead of forcing a language; zh, yue, en, ja, ko, fr, es, de, ru, it and pt can be named. Only a clip with no speech at all, answered with `422` and a `detail` of exactly `No speech transcript to align`, counts as a valid empty result — every other error stays a failure. This backend shows no word-by-word draft: a finished utterance becomes several lines at the returned timestamps, each with its own absolute time and replay position, with glossary corrections, punctuation and speaker separation applied as usual. When re-transcribing a recording, each clip may produce several lines while preview, adoption, progress and retrying only the failed clips stay counted by clip. During import and re-transcription this backend is fed long windows of up to 57 seconds: pauses shorter than 2 seconds no longer split a sentence, so a whole exchange is recognized together, and a long stretch of talk is cut at a pause before it reaches the service’s 60-second limit. Only one recognition request is in flight at a time, so the service’s single-request limit is not hit with 429 errors; a clip that failed and is waiting for its automatic retry is marked “Waiting to retry” in progress and preview instead of looking lost. If Qwen Aligner cannot be reached during import or re-transcription, HuiYi shows its address and does not switch to on-device recognition automatically. Check that your network can reach the address. Once it can, restart the import or select “Retry failed segments” in the re-transcription window. You can also switch to on-device Qwen3-ASR 0.6B or Soniox whole-file transcription.

**Live transcription mode on Windows** is set per model: edit Soniox or an OpenAI-compatible service under **Settings › Speech recognition**, then pick how audio is sent under **Live meeting transcription**. **Sentence by sentence** splits speech on this PC before recognizing it. **Send audio continuously** streams the selected sources for the whole meeting, silence included, which providers may bill by connection time; Soniox can break sentences locally or by the model, while OpenAI Realtime compatible endpoints break them locally only. File transcription APIs only work sentence by sentence. The live endpoint has its own address and key, a new address never receives the old key, and changes apply from the next meeting. An existing **Soniox continuous** setting becomes continuous sending with local sentence breaks.

**Soniox file transcription on Windows** sends the entire audio track to `stt-async-v6` after confirmation. Soniox bills by audio length, and recordings longer than 300 minutes are rejected before upload. This route does not need local VAD. Re-transcription keeps the original until you adopt the preview. If Soniox does not confirm that it created the job, HuiYi does not automatically submit it again. The automatic local fallback setting does not apply to Soniox whole-file jobs. Live meetings still use the configured real-time model.

Opening the app or its records and changing the selected model do not load local speech recognition weights. Local live recognition and voice interpreting load them on the first clip to decode, release them after five minutes without decoding when no meeting or recognition job is running, and reload them when needed. Standalone local file jobs release their weights when they finish. A successful cloud request does not load a fallback model. Echo checks and local speaker cleanup load a local model only if they need to decode audio. You can also explicitly select Qwen3-ASR 0.6B when re-transcribing a recording, or an already-installed Qwen3-ASR 1.7B when re-transcribing or importing a file.

After adopting a fresh transcription offline, sync keeps it only if the remote transcript still matches the version it replaced. Edits to words or speakers on another device take precedence; the original transcript backup stays on this PC.

## Screenshots

### macOS Native Desktop (Apple Silicon &amp; Intel)

<p align="center">
  <img src="docs/images/mac-panel.png" width="320" alt="macOS dark live panel with bilingual captions, push-to-talk interpretation, and text-to-speech bar">
  &nbsp;&nbsp;
  <img src="docs/images/mac-settings-speak.png" width="400" alt="macOS simultaneous interpretation settings with Right Option hotkey and BlackHole 2ch">
</p>

<p align="center">
  <img src="docs/images/mac-import.png" width="440" alt="macOS local audio/video file and video URL import">
  &nbsp;&nbsp;
  <img src="docs/images/mac-meeting-prompt.png" width="330" alt="Non-intrusive meeting detection prompt on macOS">
</p>

### Windows Desktop

In a narrow meeting records window, the title, action buttons, date and duration, and speaker controls appear on separate rows. Hover over a clipped title to read it in full.

The meeting list across Windows, macOS, and Android opens with its groups collapsed and Ungrouped pinned at the top. Other groups are ordered by their newest meeting in the current view. Search expands matching groups; clearing it restores the previous folds. The move-to-group menus and the group picker under **Start new meeting** list Ungrouped first, then group names in one alphabetical order, using pinyin for Chinese and ignoring case for Latin letters.

If the transcript shows one person as multiple speakers (Windows, macOS, and Android), tap or click their name and choose **Merge into another speaker…**. Compare the line counts and speaking times before confirming. For a finished meeting, the same menu can undo the latest merge until a later speaker or notes edit makes it unavailable. Merges made during a live meeting cannot be undone.

<p align="center">
  <img src="docs/images/panel-lines.png" width="380" alt="Windows dark live panel bilingual transcript">
  &nbsp;&nbsp;
  <img src="docs/images/panel-notes.png" width="380" alt="Windows live AI meeting notes">
</p>

<p align="center">
  <img src="docs/images/subtitle.png" width="760" alt="Floating desktop bilingual subtitle bar">
</p>

### Android Mobile

<p align="center">
  <img src="docs/images/android-ready.png" width="230" alt="Android home screen">
  &nbsp;&nbsp;
  <img src="docs/images/android-notes.png" width="230" alt="Android AI meeting notes">
  &nbsp;&nbsp;
  <img src="docs/images/android-lines.png" width="230" alt="Android live bilingual transcript">
</p>

---

## Quick Start

### macOS (14.2+, Apple Silicon &amp; Intel)

1. Download [**HuiYi-mac-arm64.dmg**](https://github.com/LingyiChen-AI/huiyi/releases/latest/download/HuiYi-mac-arm64.dmg) (Apple Silicon M1–M4) or [**HuiYi-mac-x64.dmg**](https://github.com/LingyiChen-AI/huiyi/releases/latest/download/HuiYi-mac-x64.dmg) (Intel) and drag **HuiYi** into `/Applications`. Runtime is bundled (no separate `.NET` install needed).
2. **First launch (unnotarized open-source build)**: macOS Gatekeeper may block the first open. Go to **System Settings › Privacy &amp; Security** and click **Open Anyway**, or run once in Terminal:
   ```bash
   xattr -dr com.apple.quarantine /Applications/HuiYi.app
   ```
3. Follow the 5-step onboarding wizard to pick Local ASR (~260 MB on-device model) or Remote ASR, grant **Microphone** &amp; **System Audio Recording** permissions, and optionally install free open-source [BlackHole 2ch](https://existential.audio/blackhole/) if you want push-to-talk simultaneous interpretation.
4. Built-in **Velopack** auto-updates check every 6 hours and use a consistent signature so macOS permissions are preserved across updates.

### Windows (10 / 11, x64)

1. Download and run [**HuiYi-Setup.exe**](https://github.com/LingyiChen-AI/huiyi/releases/latest/download/HuiYi-Setup.exe) (no admin rights or separate `.NET` needed), or extract `HuiYi.App-win-Portable.zip`.
2. Download the on-device model (or choose Remote ASR) in the setup wizard.
3. Click the tray icon and press **Start new meeting**: group, model and **Add to Todos** are always shown, with no extra dialog. In **Settings › General** the tray click can be set to quick-start a meeting, open the live panel (default) or open meeting records.

To use **Soniox** (supported on Windows, macOS, and Android), download a local speech recognition model first. HuiYi uses it for echo checks, fallback if Soniox fails during live transcription, post-meeting speaker review, and push-to-talk interpretation. On Windows, add **Soniox** under **Settings › Speech recognition › Model library › Remote** and choose it for live recognition. The default model is `stt-rt-v6` with language `auto`, sent sentence by sentence until you choose continuous sending.

HuiYi sends meeting audio and glossary hints to Soniox for live transcription. Soniox may charge for usage; continuous mode is billed for the full connection, including silence. In continuous mode, HuiYi sends up to the five most recent transcribed sentences as context when it connects or reconnects. Audio segments already uploaded are not sent to Soniox for transcription again.

With **Soniox Live** selected, **Import media** also uses Soniox for files you pick or drop (and for audio downloaded from video links on desktop). Confirm the upload before HuiYi sends the full audio track and any enabled glossary hints to `api.soniox.com`. Soniox bills by audio duration. Imports use `stt-async-v6` regardless of the live model and keep a local replay copy only if selected. HuiYi does not automatically submit another job if Soniox's response leaves its creation uncertain.

### Android (8.0+)

1. Install [**HuiYi-Android-arm64.apk**](https://github.com/LingyiChen-AI/huiyi/releases/latest/download/HuiYi-Android-arm64.apk) (or `HuiYi-Android-x64.apk` for x86_64 tablets/emulators).
2. Designed for in-person meetings, face-to-face bilingual conversations, lectures, and local audio/video import (via MediaCodec or OS Share sheet).
3. Scan the encrypted 6-digit PIN QR code generated on your macOS/Windows desktop to import AI &amp; cloud sync configs in one tap.

> **Android OS Note**: Due to Android audio isolation restrictions, Android captures via 48 kHz microphone and does not include desktop-only internal VoIP loopback capture or virtual-mic speak-back.

---

**Meeting notes templates.** With the topic timeline on, each topic starts with a one-sentence overview and up to four discussion points timestamped from the transcript, followed by any custom sections for that topic. Turning off the whole-meeting summary leaves the topic overviews in place. Turning off the timeline moves the topic sections to the end of the notes, before the whole-meeting sections.

Templates no longer generate the built-in fishbone cause analysis. You can still view and export fishbone analyses in saved notes and use custom sections for cause analysis.

**Review glossary terms (Windows, macOS, and Android).** Open **Review terms** in a meeting's notes, or **Find terms in meetings** in the glossary. You can edit new terms, add missing mishearings, or compare similar entries before saving to the project or global glossary. If the notes or glossary changed after you opened the review, HuiYi shows the updated candidates before you save. The original notes stay unchanged.

## Bring Your Own AI (or Use 100% Free / Local Ollama)

- **Zero API Key Required**: Offline ASR, speaker diarization, 5 free built-in translators (Google, Bing, Yandex, Tencent, Volcano — automatic fallback), glossary correction, and transcript/subtitle exports work out of the box.
- **Review glossary terms on Windows**: meeting notes are checked locally against the applicable global and project entries, without another AI request. Already-covered terms are folded away and excluded from the pending count; a change to the explanation alone does not need review. Confirm the target glossary before adding misheard spellings to an existing entry; its ID and other fields stay the same. Similar terms start unselected: link without changing the glossary, add spellings to the existing entry, or create a separate entry. The batch view combines compatible candidates across meetings and checks the current sources again before saving. If an entry was saved but its association failed, retry only records the association. This does not rewrite existing notes or translations.
- **15+ OpenAI-Compatible Presets**: OpenAI, OpenRouter, DeepSeek, Groq, SiliconFlow, Qwen, Doubao, Kimi, GLM, MiniMax, local **Ollama** (`http://localhost:11434`), or any OpenAI-compatible endpoint.

---

## Privacy &amp; Data Architecture

| Data | Where It Goes |
| --- | --- |
| Meeting audio &amp; recordings | Stays on your device in offline mode. Remote ASR and cloud refinement send audio to the configured provider; Soniox receives meeting audio during live transcription or the full audio track after you confirm an import. Optional local replay recordings are never synced to the cloud. |
| Transcript text | Sent to the translation engine or LLM provider you configure. With Soniox's experimental continuous connection enabled, up to five recent transcribed sentences also go to Soniox as context on connection or reconnection. |
| Glossary hints | Sent to Soniox when the glossary is enabled for Soniox live transcription or a confirmed file import. |
| API keys &amp; sync credentials | Encrypted locally via **macOS Keychain**, **Windows DPAPI**, or **AndroidKeyStore (AES-GCM)**. Never written to plain configs, exports, or logs. |
| Cloud sync (opt-in) | Syncs directly to your own WebDAV or S3-compatible bucket with optional **AES-256-GCM** client-side encryption. Zero official servers. |

---

## Building from Source

```bash
# Architecture
src/HuiYi.Core              # Shared cross-platform engine: ASR, diarization, translation, LLM, notes, sync
src/HuiYi.Platform.Mac      # macOS native bridge (C# + Swift): Core Audio Process Tap, AVFoundation, Keychain, BlackHole
src/HuiYi.Mac               # macOS Avalonia UI
src/HuiYi.Platform.Windows  # Windows native layer: WASAPI, DPAPI, VB-CABLE
src/HuiYi                   # Windows WPF UI
src/HuiYi.Android           # Android .NET 10 app: foreground mic service, MediaCodec, AndroidKeyStore
tests/                      # Cross-platform unit tests
tools/HuiYi.Cli             # Headless CLI for testing ASR, diarization, translation & audio pipelines
```

- **Windows**: `.NET 8 SDK` → `dotnet build HuiYi.sln` / `dotnet test tests/HuiYi.Tests`. See [EchoAec](tools/EchoAec/README.md) for building the native library before local packaging.
- **macOS**: `.NET 8 + .NET 10 SDK` + Xcode Command Line Tools → `scripts/mac-app.sh` / `scripts/package-mac.sh <version>`
- **Android**: `.NET 10 SDK` + `dotnet workload install android` → `dotnet build src/HuiYi.Android/HuiYi.Android.csproj -f net10.0-android`

---

## License &amp; Acknowledgements

Licensed under **Apache-2.0** (see [`LICENSE`](LICENSE)). Parts of the core processing logic (LLM conventions, summary prompts, sentence segmentation, speaker clustering rules) were ported from the open-source macOS app [Cicada](https://github.com/wquguru/cicada) (Apache-2.0); UI and product design are independent. See [`NOTICE`](NOTICE) for full third-party attributions.
