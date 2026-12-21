# Agent Onboarding

This file contains the current implementation contracts that are easiest to
miss when changing PACT:> Mission Control. Start with [Architecture](architecture.md)
for ownership and dependency direction and [Development](development.md) for
commands.

## Avalonia Product Head

Avalonia 12 is the single product head and owns the stable
`%APPDATA%/Pact` profile:

```powershell
dotnet run --project src/Pact.App.Avalonia/Pact.App.Avalonia.csproj
```

The app owns a process lease derived from that root. A custom root may be
supplied with `--data-root <absolute-path>` for isolated tests; the app refuses
to open a root already leased by another process.

The Avalonia head owns the complete main shell, terminal/browser lifecycle,
notes, prompt actions, settings, project/session creation, review coordination
and logs, Git popup, and commit/push/branch dialogs.

Root-level agent instructions live in `AGENTS.md`. `CLAUDE.md` only redirects Claude users there.

## Product Goal

PACT:> Mission Control is a Windows-first Avalonia desktop cockpit for visible
coding-agent terminal sessions. It embeds real TUI processes through ConPTY and
native WebView2/xterm.js, keeps project/session state, and adds explicit
human-triggered prompt actions.

The app must not become a headless API proxy for subscription TUI tools. Raw
selection and manual insertion actions do not submit. Prompt and shell template
actions submit when their Auto-submit option is enabled. Pact delivers review
turn notices through ConPTY to already-live TUI sessions. Participants exchange
review text through MCP. Finished review journals appear in the attention feed
with View and Close actions.

## Current Architecture

Project ownership and dependency direction are documented in
[Architecture](architecture.md). This onboarding keeps the behavioral
contracts that are easy to break while changing those components.

Web-tab monitoring preserves the same ownership boundary: Core owns typed rules,
rule validation/fingerprints, the DOM codec, and per-page state transitions;
Infrastructure owns disposable snapshots; Presentation owns loaded-tab
registrations, polling, navigation gates, and status coordination; Avalonia is
the thin WebView DOM adapter and shell/lifecycle integration. Rules are generic
configuration, never TeamCity- or GitLab-specific C# branches.

The app has one terminal WebView host with one xterm instance per live session.
Switching sessions changes which xterm instance is visible; it does not stop the
other runtime controllers or rebuild their terminal contents. Saved browser
pages use native WebView2 hosts alongside the terminal host.

Terminal tab status has two explicit layers. Core's `TerminalTabStatusEngine`
owns all evidence and the priority
`Failed -> Paused -> InputRequested -> Busy -> Unread -> None` for one session.
Presentation's `TerminalTabStatusCoordinator` owns engine membership and routes
successful controller input, lifecycle/start mode, stable screen snapshots,
selection, and window facts, then dispatches the single projected
`TerminalTabIndicator` to `SessionViewModel`. Input containing Enter and resume
start are activity evidence; every submit restarts the activity cycle, normal
start is idle, lifecycle stop/exit pauses, and failure wins over every other
state. Composer evidence is orthogonal metadata and never starts or ends
activity; only a classifier completion verdict can make a completed activity
unread.

The browser-side terminal host waits for a one-shot 500 ms quiescence debounce
after xterm writes, captures the live screen from `buffer.active.baseY` rather
than the user's scrolled viewport, reconstructs wrapped physical rows into
logical lines, and posts only changed stable snapshots. It also preserves physical
rows and compact UTF-16 Dim ranges for the bottom 15 rows. Null ranges mean
uncaptured styling; an empty range list means the row was inspected and has no
dim text. Snapshot dedupe includes wrapping and Dim ranges, so an identical
suggestion becoming ordinary input produces another observation. Snapshot dedupe is
reset before each submitted activity, so a command returning to the same final
screen still reports completion while repeated redraws within that activity
remain deduplicated. The coordinator selects an `IAgentScreenProfile` per `AgentKind`:
Claude and Codex check Busy first, so `esc to interrupt` wins over any Done
marker on the same screen. Claude reports Done for a capitalized past-tense
verb with a duration (`Worked for 2m 30s`, `Cooked for 12s`, `Sautéed for 3s`),
since the verb changes but its shape does not; Codex reports Done for
`Worked for`, its usage hint, the composer's long divider rule, or its
`>_ OpenAI Codex (v…` start banner, which is the only marker on a fresh or
`/clear`ed screen and lets such a session become ready. The same
markers end the assistant message that each profile extracts, so a screen may
carry unrelated text between the message and its closing marker. The classifier
reports `InputRequested` with the pending question as its status line.
The folder-trust status identifies which startup action the menu allows.
Keyboard hints can vary in case, spacing, separators and trailing shortcuts.
Keep the trust question, selected option, alternative and key actions paired
when updating a menu. A new hint must never turn an unrelated question into
an automatic confirmation.
Reviewer startup matches the trust controls without requiring them to end
the screen. Clients may append arbitrary status lines. For the Codex Quit
menu, an unfamiliar suffix limits automatic confirmation to reviewers.

An idle Agy composer may still have a live panel below its closing rule.
Count agent rows and timestamped commands ending in `running`
only in that panel. A foreground question or activity takes precedence.
The tab stays busy while background work remains.
An hourglass replaces the spinner during this wait, including when Claude
reports remaining shells or background agents. This is a visual substatus
of Busy. It keeps the activity epoch and delivery queue intact. A question
takes priority, and waiting alone never triggers an unread notification.

The classifier also reports `PromptIsEmpty`: `true` means delivery may treat
the composer as empty, `false` means it contains reliably detected unsent text,
and `null` means the screen cannot answer. Claude and Codex inspect Dim only
inside a recognized current composer, excluding its boundaries and footer:
dim suggestions are empty input and ordinary styled text is a draft. Missing
styling, cropped boundaries and selected question-menu rows remain unknown.
Codex requires its context footer; ambiguous prompt-like draft continuations
also remain unknown. A recognized current composer supersedes historical
folder-trust and session-picker text above it.
Text-only observations keep the conservative fallback. Work-state regexes remain
text-based; composer evidence never starts or ends activity. Pwsh reports Done when the last non-empty line
matches `PS …>`; otherwise these profiles report Unknown. Agy (Antigravity CLI)
uses a bordered `>` composer. Only reviewer startup can confirm Agy's workspace
trust dialog, and only when the complete menu has **Yes, I trust this folder**
selected. Other Agy sessions leave the choice to the user.
While the footer indicates work, Agy's current action comes from the spinner
line directly above the composer and optional `└ Tip:` line. Keep the action
and elapsed time, excluding the animated glyph and earlier tool summaries.
When the main prompt is idle, each active `● Agent(...)` row in the panel
below the composer keeps the tab busy. Count wrapped rows only once and
give foreground actions and selection prompts priority over this count.
Conversation transfer uses the local Agy CLI's `presence/<id>.lock` held by
the terminal process tree. An ambiguous live session cannot fall back to
a saved ID. Read completed dialogue from `conversations/<id>.db` with a
read-only SQLite snapshot. CLI 1.6.0 requires SQLite user version 1 for
resume. The Protobuf subset in `Sessions/AgyHistory.proto` intentionally
omits thinking, tool calls, settings and credentials. Publish the new file
under its own ID and let Agy maintain the shared index. Verify schema changes
by opening a synthetic conversation with the installed CLI via ConPTY.

The host sends LF for both Shift+Enter and Ctrl+Enter. For Agy, AgentKeyEncoder
maps this standalone key to CSI 13;2u so the composer inserts a newline.
On graceful stop and current-conversation restart, capture the complete UUID
in the new `agy --conversation=<id>` exit line even after a previous capture.
The user may have changed conversations with `/resume` or `/clear`. A manual
process exit can also supply the ID. The preset falls back to `agy --continue`
for the latest conversation in the working directory until an ID is known.
A bare `agy --resume` requires an argument and cannot open
a picker. Hermes and Custom use the
quiescence fallback: a stable snapshot reports Done during active work, while
the engine ignores Done when idle. Raw PTY/display output is not status
evidence. For diagnostics and profile-rule tuning, inspect
`TerminalTabStatusEngine.LastScreenSnapshot`.

Selection, window visibility (`IsVisible && WindowState != Minimized`), and
window activation are facts supplied by the view; activation uses the foreground
root HWND so focus inside the WebView2 child still counts as app activity. Core
has no Presentation dependency. A completion is acknowledged whenever its tab
is selected in a visible active window, regardless of which fact changed last.
`HasUnreadCompletions`, taskbar attention, and the tree glyph are consumers of
that projection, never separate status owners.

ReviewRelay notifies a participant with a short terminal trigger. The agent
reads its turn over MCP and submits its answer using the returned turn ID.
Pact sends the trigger through the same sender as other programmatic prompts.
When the client captures the mouse (Codex and Claude in their fullscreen modes),
Pact reuses matching clipboard text or offers it temporarily, excluded from
Windows clipboard history and sync. An SGR right click makes the client paste it itself, because Codex
on Windows reads console key records and gets a bracketed paste one key at a
time. The right click is preceded by a left click one cell after the composer's
draft, found on a fresh capture: an agent with text selected in its history does
not paste on a right click, and the left click clears that selection and puts the
cursor at the end of the draft, so successive pastes add to it. Without a
recognized composer the click goes to the top-left cell. Enter follows only once the session output shows the paste (a `[Pasted`
placeholder or the end of the text); a bracketed paste waits for the same echo.
For a temporary clipboard offer, Pact also waits until Windows requests the
text. Pact restores the saved formats after the wait if a newer copy has not
replaced the offer. If the right click was queued but no read came before the
timeout, Pact keeps the temporary text available for that click and restores
the snapshot after a read or on normal shutdown. It uses bracketed paste when it cannot safely save
the clipboard. A clipboard change between the right click and paste
confirmation prevents automatic submission.
A paste that never shows is not submitted. Templates, selection actions,
MCP `pact_send_message`, and Pact notices use
`SessionRuntimeCoordinator.DeliverPromptAsync`. It holds the session for the
whole delivery and refuses automatic submission when the agent is waiting for
an answer. It can deliver while the agent is busy or the composer contains text.
Manual actions start a stopped session and wait for readiness. MCP
callers start one with `pact_start_session`. Pact checks stable startup screens
on every launch, including manual starts. It sends at most one Enter per process
when it recognizes the folder-trust dialog. For Codex's **Folder access** menu
this requires the startup dialog with **Trust and continue** selected. Claude
folder trust is automatic only at reviewer startup. When **No, exit** is first
and selected, Pact moves down once and waits for a stable screen showing
**Yes, I trust this folder** selected before sending Enter. xterm focus,
device attribute and mode reports reach the process but do not count as
typing. A batch containing any user key still blocks reviewer confirmation.
A prompt
sender waits on one bounded budget covering first output, the settle delay, and
trust handling. Right before prompt submission, Pact checks a fresh screen capture
(`ITerminalWebViewHost.CaptureScreenAsync`) for a question. After Enter, Pact
confirms delivery only when a fresh capture shows an empty composer.
If a capture still shows the text, Pact repeats Enter once; it never pastes
twice. Sessions whose profile reads no composer end as submitted.

Review runs use the role and turn ID returned by `pact_get_review_turn`.
An explicit `approved: true` on the reviewer's submission completes the run.
An author reply at the round limit ends it as `MaxIterationsReached`.

`Settings/scenarios.json` stores named review types with `reviewRules` and
`defaultStrict`. Reviews use the saved positive `maxIterations` when present
and otherwise allow five rounds. The request can override that limit. The renderer puts rules in the first
reviewer turn and supplies the exchange instructions for every turn.
`pact_request_review` accepts optional `strict` and `maxIterations` overrides.
Known `reviewLoop` entries retain their custom IDs. Loading existing settings
reads recognized criteria from the legacy format and preserves the file.

## Runtime Data

The default data root is `%APPDATA%/Pact`; `--data-root X` uses exactly `X`.
It has four top-level directories with explicit ownership:

- `Settings`: durable JSON (`projects.json`, `root-tabs.json`,
  `review-profiles.json`, `agent-control.json`, `orchestrator.json`,
  launch, prompt, web, review type, Git, and recent-directory settings,
  window layout, and appearance) plus `Settings/Notes/<key>.md`. Notes are keyed from the
  normalized project root and are never deleted by hiding the tab.
- `WebView`: one shared WebView2 user-data folder. Browser pages use its default profile so cookies and login state survive. Terminal xterm uses the named `PactTerminal` profile. At startup browser cleanup removes only `DiskCache` older than 72 hours; cookies, Local Storage, IndexedDB, CacheStorage, Service Workers, passwords, autofill, and settings remain. The terminal profile is cleared completely.
- `Logs`: disposable application logs, split by UTC day and 5 MiB segments; files older than 72 hours are removed by `LastWriteTimeUtc`. Browser-tab WebView lifecycle phases (`webview browser:<pageId> …`) are appended here so a tab that ends up in a bad native state stays diagnosable after its in-memory trace is gone. Review notification delivery logs metadata about the run, turn, and delivery outcome. Every prompt delivery appends one metadata-only `delivery …` line naming the session, sender, start, admission, paste kind, stage timings, repair, keyboard interference, and outcome.
- `Temp/Session`: disposable atomic-write staging and other run-local data; it
  is cleared best-effort at startup and shutdown.
- `Temp/Retained`: disposable owner-managed caches and is not blanket-cleared.
  `Temp/Retained/WebMonitoring/<webPageId>.json` is the monitoring owner’s
  atomic snapshot cache. Startup sweeps malformed and orphaned snapshots; each
  owner defines its own validity and cleanup.
  `Temp/Retained/AgentControl/pact-mcp.json` is the generated agent-control
  configuration, rewritten at every launch that needs it.
  `Temp/Retained/PactSkills/PactMcpSkill.md` and
  `Temp/Retained/PactSkills/PactCommonSkill.md` are atomically published,
  Pact-owned session guidance. Housekeeping may remove stale Pact-owned files
  there, but user-authored settings and notes never belong in this directory.
  The Markdown contains no bearer token, endpoint, or other credential.

Pact does not persist terminal output. Terminal history after resume belongs to
the external TUI, and the live xterm buffer supports the current process.
Review logs live in the project's `.pact/reviews` directory.

## Agent control connection

Sessions reach Pact's tools through one loopback MCP endpoint; the bearer token
identifies the session, so there is no per-session endpoint. The launch
arguments that carry that connection follow the **agent kind**, not the launch
profile. `AgentControlArgumentTemplates.For` supplies Claude's `--mcp-config`,
Codex's `-c mcp_servers.pact.*` overrides and Agy's `--add-dir`. Kinds absent
from it launch unconnected. Saved sessions of a supported kind connect on
their next start or resume when agent control is enabled.

Each launch revokes the session's previous token and issues a new one, then
materializes only the carriers its template names: `{configPath}` writes
`Temp/Retained/AgentControl/pact-mcp.json`, `{endpointUrl}` carries the address,
and `{tokenEnvVar}` names the environment variable holding the token.

For Codex and Claude the credential lives only in the child environment. Claude's document
names `${PACT_AGENT_CONTROL_TOKEN}` rather than the credential itself, so it
holds no secret, is identical for every session, and one retained file serves
them all — staging it per session would have cleared it out from under live
agents at the next startup.
It must declare `"type": "http"`: an agent that cannot tell a remote server from
a local one rejects the whole configuration. Agent-owned configuration files
outside the Pact data root are never edited.

For Agy, `{agyDirectory}` points to `Temp/Session/agy-<hash of Pact session ID>`.
The same workspace carries skill policy in `.agents/skills.json` and selected
catalog connections alongside Pact in `.agents/mcp_config.json`. Catalog rules
also work when agent control is off. Native MCP declarations come from
`~/.gemini/config/mcp_config.json` and the project's `.agents/mcp_config.json`.
The native editor toggles their `disabled` flag only after explicit Apply.
Agy gives global names priority over both workspaces. Mapping **Off** for a
global name adds `mcp(name/*)` to the session deny list. Preserve the existing
CLI deny list because Agy replaces that array. This blocks calls and can leave
the process running. Agy also replaces the allow list. At every launch and
resume, merge the session-only grant `mcp(pact/*)` with the current `permissions.allow`
from `~/.gemini/antigravity-cli/settings.json`. Keep user rules in the temporary
session settings file and out of the command line.
For project-only names launched from the project root, the extra workspace
can override `disabled`. Never stage a project's command in a different working
directory. A profile supplying its own `--settings` owns its native rules.
The installed `agy.exe` supplies reviewer choices via `models` and quota pools
via `usage --json`. A single read can populate multiple rows for one profile.
Keep the rows together and discard every pool when the profile identity changes.
The CLI-specific skills in `~/.gemini/antigravity-cli/skills` and
`~/.gemini/skills` take priority over manifest exclusions.
Agy skips Windows junctions during discovery. After preview and Apply, external
skills use absolute package paths in the native `entries` array of
`~/.gemini/config/skills.json` or `<project>/.agents/skills.json`. Launch and
catalog inspection must never silently repair missing entries.
The hash keeps arbitrary saved IDs inside a single path segment. Pass this
directory again on resume, even when Agy lists it in the conversation metadata.
Its `.agents/mcp_config.json` contains `serverUrl` and the literal bearer
header because Agy does not substitute environment variables there. The
launcher removes the file after revoking the token. Never copy it to a
retained directory or log it. The workspace's `AGENTS.md` points to published
guidance. The session-only `mcp(pact/*)` rule allows all tools on the built-in
Pact MCP server. If the command supplies `--settings` or `-settings`, keep
those settings and omit the automatic grant.

`Settings/agent-control.json` owns the fixed loopback port and an `enabled`
switch; a missing or unreadable file keeps the connection on.

Pact also appends a short conditional instruction to every Codex or Claude
launch it owns: ordinary project sessions, ROOT sessions, reviewer-created
sessions, restarts, and resumes all pass through the same composition path.
The instruction points at retained files instead of inlining their bodies into
the system context or later prompts. With agent control enabled it says to read
`PactMcpSkill.md` before first use of the `pact` MCP server and to read
`PactCommonSkill.md` for Pact behavior or missing-tool questions. With control
disabled it names only the common file. Neither file is read unconditionally.

For Agy, Pact copies both published instructions into the session's existing
`--add-dir` workspace. Its `AGENTS.md` points to those local copies. Revoking
the session removes the copies along with its MCP configuration.

When creating a Codex reviewer tab, Pact adds `--approve-for-me` unless the
profile already supplies it. Codex routes permission requests through automatic
review. This leaves saved commands and ordinary terminal profiles unchanged.

The selected profile's command and account/model flags remain authoritative.
Pact appends structured arguments only after choosing direct process launch or
the PowerShell fallback. Direct arguments use Win32 quoting; the fallback uses
an encoded PowerShell script with a literal argument array, preserving spaces,
quotes, dollar signs, backticks, and other path metacharacters. Claude carries
the instruction inline through `--append-system-prompt`. Codex carries it as an
invocation-level `developer_instructions` value, overriding the same key from
an explicitly selected Codex config profile without replacing any other
account/model profile values.

Codex receives `-c check_for_update_on_startup=false` on Resume and on automatic
launches, including review, checkpoint restoration, and prompt-driven starts.
Manual fresh starts use the configured Codex update behavior, including when a
manual Resume falls back to a fresh start. The override applies to the launched process
and follows Pact's embedded-mode rule even when MCP is off.

Skill publication is attempted before external settings and terminals are
initialized. If it fails, Pact records a diagnostic and continues to inject
the MCP connection, but does not emit instruction paths that were not confirmed
as published.

An ordinary project credential can read its exact Notes text and opaque
revision, append text, or replace the complete buffer using that revision.
Replacement may intentionally use empty text; a stale revision returns a
conflict without overwriting either side. ROOT credentials have no project
Notes. Browser creation and file-first review requests remain owner-scoped.

The endpoint declares `tools.listChanged=true`. A bearer-authenticated GET
opens an SSE stream for server notifications; accepted JSON-RPC calls continue
to use POST. An idle stream carries a `: keepalive` comment every 15 seconds, so
a client that went away is detected by the failed write and its subscription is
released. The initialize response returns an opaque `Mcp-Session-Id` derived
for that bearer, and a supplied id must validate against the same bearer before
the request is routed. Claude may open its authenticated GET stream without the
session header, matching its current client transport behavior.

`ReloadExternalSettingsAsync` fingerprints only sorted review type and profile
IDs after both live snapshots have reached their success, retained, or
fallback state. If that fingerprint changes, ordinary connected clients
receive `notifications/tools/list_changed` and can re-run `tools/list` without
restarting their terminal. A failed review-profile read retains the prior
snapshot; malformed review-profile JSON follows the reader's empty-snapshot
contract. A malformed review-types file installs built-in defaults and notifies
only when those ids differ from the previous live set. Display names, commands,
ordering, and unrelated settings do not notify. There is no external file
watcher: hand edits take effect only at the Settings reload boundary or after
application restart. The orchestrator catalog is fixed separately and is not
subscribed to these notifications.

## Orchestrator

The current desktop composition leaves the orchestrator disabled and hides
Hermes sessions in the tree. Its settings and saved sessions stay on disk.
The following contracts describe the retained implementation.

The pinned row above ROOT owns exactly one Hermes session. It has a selectable
terminal and cross-session MCP rights, but no project ownership. It can inspect
projects, ROOT, live session state, retained stable screens, subscription
usage, and active reviews. Detailed review state includes the current step,
manual or attention pause, pending pause request, expected agent/task/response
file, and in-memory journal. Pause is cooperative at a safe boundary; Resume
continues an established pause and does not cancel a merely pending request.
Prompts still use the same visible-terminal path as a human.

The orchestrator can read, append, and revision-safely replace Notes only for
projects in `Workspaces`; `PausedWorkspaces` are not targets. It can list
active or paused saved web tabs under those running projects and ROOT. Resuming
a tab loads it in the background without changing selection or focus. HTML
inspection requires an already-active host and returns best-effort live
`documentElement` fragments in UTF-16 code units, defaulting to 100,000 and
capped at 200,000 per call. If the URL or `totalLength` changes while paging,
the caller must discard prior fragments and restart at offset zero.

There is no orchestrator Git, project Markdown/document, arbitrary JavaScript,
or scenario-start tool. Ordinary session credentials cannot enumerate or
invoke the orchestrator tools. Selecting the pinned row gives it the same
accent background, accent border, and leading edge as an ordinary selected
terminal; selecting another item restores its tier styling.

`Settings/orchestrator.json` owns the singular slot record: launch command,
working directory, durable bearer credential, lock/unlock prompts, and the
orchestrator and workstation-lock switches. Both switches default to off.
Disabling the orchestrator stops the process and immediately clears its
credential from the endpoint without deleting either settings or its Hermes
profile. Reissuing the credential rewrites the profile `.env` and invalidates
the old credential in the running shell.

The retained provisioner uses the installed `hermes` CLI to create the
named `pact` profile. `HermesHome.ResolveRoot` mirrors
Hermes' root rules:

- on Windows the native root is `%LOCALAPPDATA%\hermes`, not `~/.hermes`;
- on other platforms the native root is `~/.hermes`;
- blank or absent `HERMES_HOME` uses that native root;
- a `HERMES_HOME` outside the native root replaces it;
- if that value names `<root>/profiles/<name>`, the owning root is
  `<root>`; a value already inside the native root still resolves to the
  native root.

The dedicated profile therefore lives at
`<Hermes root>/profiles/pact`. Pact owns only its MCP block in `config.yaml`,
the generated `SOUL.md`, `.env`, and
`skills/pact-status-report/SKILL.md`. Provisioning preserves unrelated YAML
keys, backs up user-owned template/configuration content before replacing it,
and reports each artifact separately. The `.env` contains the loopback
endpoint and durable bearer credential; do not copy it into ordinary launch
profiles or persist it in terminal output.

The slot starts only when provisioned and enabled. Unexpected process exit
uses bounded restart backoff. Tier Stop, disabling the switch, and application
shutdown are intentional stops and never restart it. Windows session-change
notifications are registered only while both the slot and lock detection are
enabled. Lock/unlock prompts are submitted once to the live slot; a missed
delivery becomes visible tier state rather than an exception.

Stable screens, extracted agent messages, and their current/stale marker live
only in the per-session status engine. Stopping or removing a session discards
that state. Keep it out of `orchestrator.json`, logs, transcripts, and review
logs.

## Project Board contracts

Board is a native project tab backed by `Settings/Boards/<ProjectNoteFileKey>.json`.
Changing the root uses another board key and preserves the old file. No card
Markdown, transcripts or journals are written into the project repository.
The store accepts schema 1 and preserves malformed/unsupported files for repair.

Cards have Backlog, Ready, InProgress, Verification and Done states. Transitions
are explicit and unrestricted. Done is a completed closure condition, not merely
an agent finishing its turn. Only Done can be manually archived; restore appends
to Done. Comments retain author labels after session removal and may be deleted
by any user or ordinary agent in the project. Jira URLs are references only.

All active cards fit one response (maximum 200). Title/description/comment/Jira
limits are 256/16384/4096/2048 UTF-16 units. Archive pages use stable card numbers
(`afterNumber`, default 50/max 100); comments use stable numbers (`beforeNumber`,
default 10/max 20), so deleting a boundary does not invalidate traversal.
Summary responses omit descriptions and comment bodies. Each supported response
with maximum permitted text fits within 1 MiB UTF-8 after JSON escaping.

Use the shared `ProjectBoardWorkspace` for UI and MCP. Do not cache an independent
mutable board in the view, or require opening Board before agent operations.
`expectedCardRevision` protects fields; `expectedOrderRevision` protects explicit
movement and `take_next`. A pure reorder ignores unrelated field changes.
After a lost create/comment response, inspect data before retrying. After a lost
take response, never obtain a new token merely to retry the same intent.

Pending title/description edits use Clean/Dirty/Saving/Conflict/Failed. Comments
and unrelated fields rebase without discarding text. Same-field changes require
explicit resolution. Failed/conflicting edits block departure to another project
and normal close; same-project navigation retains the editor for later resolution.
See [manual Board checks](manual-tests/project-board.md) for native interactions.

## Packaging

The only supported package is framework-dependent `win-x64`
(`SelfContained=false`). A complete `tools/Publish-Pact.ps1` run requires the
pinned Inno Setup compiler path and emits ZIP, Setup, standalone SPDX, and one
checksum manifest. The common payload contains exactly one framework-dependent,
single-file `Pact.Updater.exe` at its root. Its product version must match
`VersionPrefix`; ZIP and Setup consume the same bytes, and the helper appears in
the SPDX file inventory. Release checksum lines have exactly
`<64 lowercase hex> *<filename>` followed by LF, including a final LF.

The publish script cleans only `artifacts/publish/win-x64`, its disposable
updater publish directory, and the selected version below `artifacts/release`.
It fails if the payload contains a missing, duplicate, misplaced, or
wrong-version updater, PDBs, Linux/macOS, win-x86 or win-arm64 runtime folders,
or exceeds 80 MiB. Do not add another RID until the bundled ConPTY payload
exists for that architecture.

Inno uses `UsePreviousAppDir=no`. Its code-backed default directory reads the
nonempty `InstallLocation` from the exact current-user uninstall key
`Software\Microsoft\Windows\CurrentVersion\Uninstall\PactMissionControl_is1`
and otherwise falls back to
`%LOCALAPPDATA%\Programs\Pact Mission Control`. Thus ordinary interactive Setup
still remembers a custom directory, while the updater's explicit `/DIR` always
wins and targets the parent of the running executable.

Update discovery accepts only stable tags matching exact
`vMAJOR.MINOR.PATCH`. Pact checks at startup and hourly, applies GitHub
rate-limit reset/backoff, and downloads only after user consent. A package is
ready to apply only after the exact Setup checksum has been verified. The
persistent restart action appears when no terminal reports activity, no review
is active or paused, and shutdown has not begun; the handoff checks that safety
again immediately before launching the helper.

The helper waits for the source Pact PID and for same-iteration exclusive opens
of the installed `Pact.App.Avalonia.exe` and `conpty/OpenConsole.exe`. It then
rehashes Setup, invokes it with silent no-close/no-restart arguments and
`/DIR=<running executable parent>`, deletes the staged package, records one
terminal ticket outcome, and relaunches the exact Pact path. The ticket path is
derived directly from the opaque restart id; restoration never scans sibling
handoffs.

Ordinary startup and soft restart share an overlay on durable project, ROOT,
layout, and browser state. Ordinary startup reads `Settings/session-state.json`;
a valid one-time update ticket takes precedence. The checkpoint is frozen before
shutdown's resume capture and process stop, and held during startup restoration.
It restores only the terminal/browser set that was active at capture time,
selection, orchestrator state, and unread markers; paused items remain paused.
Unread is applied after final selection, so a temporary startup selection cannot
acknowledge another tab. Historical busy/input-request/composer/readiness facts
are never restored. Manual `Read later` bookmarks live in their owner records,
survive restart, and clear only through a second double-click on the agent row.
Agent resume uses the configured resume command; an extracted conversation id
resumes that conversation directly. Without one, Codex and Claude can open
a picker and Agy uses the latest conversation. When no usable resume command is configured, Pact
cold-starts that terminal and names the fallback in the restoration summary
instead of skipping it.

To exercise restoration independently of update installation, run the
soft-restart native gate against an existing publish directory; the gate never
builds or publishes the product:

```powershell
rtk proxy pwsh -NoProfile -File tools/Test-PactSoftRestart.ps1 `
  -PublishDirectory ./artifacts/publish/win-x64 `
  -DataRoot ./artifacts/soft-restart-data
```

`DataRoot` must resolve to an absolute path that does not exist. The gate copies
the publish into a unique disposable installation, creates only an isolated
probe profile, and exercises the `RestartOnly` handoff. PASS
requires exact restoration of one resumable agent terminal, one cold-started
non-agent terminal, one background browser tab, selection, and unread state;
one-time ticket consumption; natural exit of the exact Pact and terminal PIDs;
and exclusive read/write access to both `Pact.App.Avalonia.exe` and the bundled
`conpty/OpenConsole.exe`. Failure cleanup targets only PIDs created by or
reported from that isolated gate and never kills processes by image name.

## Right Panel Prompt Actions

The right panel starts pinned. Unpinning leaves a tab on the right edge
and expands the terminal. Click the tab to open the panel over the terminal.
Select the pin to restore the docked layout.
When a session needs attention, the tab shows an indicator. Select the tab
to see the feed across running projects, ROOT and the enabled orchestrator.
The pin preference is saved with the window layout.

- Selection actions use one contextual cursor popover over the center pane.
  Terminal mouse selection anchors it to the xterm completion point; Claude
  OSC 52 copy uses its supplied point when available and otherwise falls back
  to the center pane. Codex copies its selection straight to the native
  clipboard, so a mouse release inside a mouse-tracking application opens a
  one-second watch on the clipboard sequence number; a change within it opens
  the popover at the release with the clipboard text, and an OSC 52 copy or any
  newer gesture ends the watch. Notes mouse selection uses an editor-local point, while
  keyboard selection falls back to the center pane when Avalonia exposes no
  reliable selected-range rectangle.
- xterm publishes a completed selection only from its own mouse-up handling,
  after the pointer release the popover anchors to, so the browser host holds
  the release point and completes the selection when xterm publishes it. Never
  complete a selection from the pointer release alone.
- The popover position travels as popup anchor offsets. An empty
  `PlacementRect` is discarded by the platform positioner, which then places
  the popup at the placement target's origin.
- Agents that own the mouse keep their selection outside xterm and inside a
  native web view, where neither a selection change nor an Avalonia light
  dismiss can report that it is gone. The browser host reports a dismissal when
  the user presses or types inside a terminal, and the shell closes a popover
  belonging to that session. The pointer anchor survives the mouse reports such
  an agent sends through the input channel and is dropped on typed input.
- The right panel remains independent while the popover is open: its `Actions`
  block and `Usage limits` stay visible and usable.
- The popover offers a visible `Raw selection` / prompt-template list for
  templates whose body contains `{selectedText}`. Its compact target tree shows
  only the source-owner ROOT or project group. `More targets…` expands to the
  complete eligible ROOT/project/session tree across unpaused ROOT tabs and
  active projects. Web pages and paused ROOT sessions are excluded.
- Selection actions paste into a chosen visible terminal without pressing
  Enter, or append into eligible project Notes without overwriting existing
  text. A selection from Notes can target a terminal; a terminal selection can
  target another project's Notes.
- The right panel `Quick actions` block shows current-session actions only.
  Agent sessions (`codex`, `claude`, `hermes`) show prompt actions and paste
  without Enter. `pwsh` shows terminal-command actions and submits them with
  Enter.
- Below `Quick actions`, selected terminals show classifier verdict and
  description, derived indicator, composer/input-request state, content-free
  composer evidence, activity epoch, viewport, lifecycle, working directory,
  and classification time. Selected web tabs show their full resume URL,
  browser state, monitor status, matched rule, last observation/revision,
  unread state, poll schedule,
  navigation, and the last sanitized monitor error. Updates are event-driven;
  raw terminal-screen snapshots are not exposed or persisted.
- `Appearance -> PACT Dev Tools -> Show selected tab details` hides only that facts block.
  Transient action and error status stays independent.
- `Appearance -> PACT Dev Tools -> Show external process metrics` is default-off and effective
  only while selected-tab details are visible. For the selected live terminal,
  it shows the root PID and process-tree count, combined working set, and CPU
  normalized to total logical-processor capacity. For a selected loaded web
  tab it separately shows renderers attributable only to that page and the
  shared WebView2 browser/GPU/utility or multi-page renderer processes. A
  renderer owned only by another tab is excluded. Working set is available on
  the first snapshot; CPU shows `Sampling…` until the second two-second sample.
  The data remains in memory. Selection changes, stopped sessions, hiding
  details, and disabling the option stop the corresponding polling. A paused
  or unloaded web tab is reported as `Not loaded` and is never resumed for
  metrics. A failed Windows or WebView2 snapshot is shown as unavailable
  without affecting the terminal or browser.
- Paused projects are restored from the left `Projects` header menu, not from
  the right panel.

## Project Overview and Docs

Clicking the project opens `Overview · Docs · Changes · Review logs` (Changes
is available for Git projects). Notes always occupy the lower two thirds of
Overview, using the same retained document and store as MCP Notes operations.
The upper third scrolls independently and contains repository information,
installed IDEs, folder navigation, active reviews and durable project links.
There is no separate Notes tree row or visibility toggle.

Changes defaults to Uncommitted (HEAD or empty tree → local disk). Unmerged uses
merge-base(HEAD, merge target) → local; Unpushed uses the exact configured tracking
ref → local. Both include commits and net disk edits plus nonignored untracked
files. Unpushed falls back to Unmerged only if no tracking is configured; a gone
configured ref is unavailable. Behind/diverged tracking explicitly warns that
remote-only work appears as local reversions. Remote refs are local observations
from the last fetch/pull; nothing automatically fetches.

The merge target is automatic remote default (origin preferred, otherwise a
unique remote default), then local main/master excluding the current branch, or
manual. It is never inferred from tracking. Manual choice lives in memory per
project/branch. Each scope has an independent right-panel summary. Unmerged and
Unpushed keep All changes / Uncommitted / individual local-side commit filters;
commit history is bounded and paged at fifty, and each commit shows its own
first-parent patch rather than decomposing the net aggregate. Choose commit
also accepts standalone history or SHA/ref. Initial commits use the empty tree.
Historical text comes from Git objects with binary/size placeholders; local
Markdown assets/links remain unavailable in historical views.

Explicit Pull (rebase) invokes fixed `pull --rebase --no-autostash` through the
existing Git panel operation gate and log, with a fresh attached-branch,
tracking, clean-index/tree, no-conflict and no-merge/rebase check. It is distinct
from the configurable Git panel Pull (default `--no-rebase`); hiding Pull hides
both. No automatic stash/discard/retry or conflict resolution occurs. Inspect
status/logs and resolve or abort through existing actions; continuing a stopped
rebase is an explicit terminal action. Refresh occurs after failures too, since
fetch may have updated refs before rebase fails.

One existing observer refreshes summaries while immutable commits stay frozen.
Source/file/ref generations reject obsolete results; navigation and dialogs
reserve source intent before awaits. A generalized editor lease retains local
base/text while summaries update; source/owner departure releases it. No new
restart selection state, poller or history storage is added.

Local remarks retain their comparison-base SHA with no target SHA. Old-side
placement validates that captured base blob/original rename path/line, independent
of actual HEAD; New placement keeps captured text snapshots. Row marks and editors
require base identity in every mode. Reopening a local remark shows an explicit
Fixed base versus live local view; scope/filter actions leave that view.
Historical remarks retain both target and base SHAs, even after refs move.

All remark threads remain in `.pact/remarks.json`. Optional `TargetCommit` and
`OriginalPath` anchor fields identify historical threads; absent target means
local content against the captured base. Open/Resolved, draft counts and Send are project-wide: one delivery
includes pending messages and typed replies of all open project threads across
local scopes and commits. Only per-file/row marks follow the displayed source.
Historical placement is the captured line with `outdated: false` in UI, prompts
and MCP. Source buttons reopen a thread's commit/file, and source switching
retains typed replies. New builds read older records; saving historical threads
with a pre-feature build is unsupported. There is no sidecar or separate id
counter.

When the project's entire observed remark list becomes resolved with no pending
deliveries or saved/typed replies, Changes offers an inline cleanup question.
No retains all threads and does not re-prompt on ordinary refresh/navigation.
The explicit cleanup button remains available for an eligible saved list,
including after restart; loading resolved records alone never prompts. The
cleanup scope is the complete project-wide Open/Resolved collection, regardless
of displayed scope or target SHA, not a ReviewRelay run. Confirmation compares the entire
captured project list under RemarkBook's mutation gate; added/reopened/changed threads
invalidate it without partial deletion. A failed save retains retryable state,
relevant editors are disabled during persistence, and ids are never reused.
This does not introduce automatic retention or prune shared text snapshots.

Docs lists every project Markdown file in the right panel's Documents tree.
Its first activation opens the root README.md when available; later activations
retain the selected file. Startup checkpoints retain the actual project tab and
Markdown relative path. Legacy Notes selections restore Overview without
starting stopped terminals. Leaving or pausing the owner invalidates pending
document navigation; document buffers and revision-aware saves remain owned by
the project's single DocsAndNotesWorkspaceViewModel.

The explicit `Preview | Editor` segmented control shows the current mode.
Notes defaults to Editor, project files default to Preview, and each document's
manual choice is retained while the pane remains open.

Project Markdown files are edited in place. They use revision-aware atomic
autosave: if disk changed while the local buffer was dirty, saving stops and
the pane offers `Reload from disk` or `Save mine`. A clean active document is
reloaded automatically after an external change. App-owned Notes retain their
existing `%APPDATA%/Pact/Settings/Notes/<key>.md` persistence. Completing a
non-empty mouse or keyboard selection opens the shared center-pane selection
popover without changing autosave, caret, or per-document selection ownership;
an empty completion closes it.

## Important Terminal Compatibility Decisions

- Usage-limit rows preserve their last successfully parsed limits across refresh failures. `?` shows the latest raw source response from the current attempt and is hidden when that response is empty, while `!` independently shows the latest execution or parse error; both can appear together. A resolvable Claude command is authoritative for that profile and never falls back to shared statusline data after a failed or unparseable attempt.
- Terminal tab status is event-driven; stable snapshots use the browser host's one-shot quiescence debounce described above. Do not add a second status timer or mutate UI glyph flags from terminal callbacks.
- Terminal output is batched before crossing the C#-to-WebView bridge: 33 ms for the active session and 100 ms for background sessions, with immediate flush on activation. The browser receives these prebatched writes without a second delay, retains xterm callback backpressure, and exposes passive C#/JS performance snapshots. Cursor blinking is enabled only while the selected terminal pane is visible in the active, non-minimized window. All sessions share one terminal page and its main thread, so non-selected xterm instances are removed from layout with `display: none`; xterm pauses rendering only through an IntersectionObserver, which ignores `visibility: hidden`, and background output would otherwise delay typing echo and session switches.
- Right-click inside xterm is handled by `terminalHost.js`: with selection it copies. Without selection, an application tracking the mouse receives the click and pastes from the clipboard itself (Codex reads console key records on Windows, so a host paste reaches it one key per character and its paste detection splits long text); otherwise it requests paste from the application host. The rule depends only on xterm mouse-tracking state, not on the agent. Browser context menus are disabled.
- Clipboard paste is written by the C# session runtime without Enter: a right
  click for a client that captures the mouse, otherwise a bracketed paste. CRLF and standalone CR are normalized to LF before the backend write;
  do not route clipboard text through browser-side `term.paste()`.
- Keyboard Ctrl+V arrives from xterm as VT `0x16`. The C# keyboard-input
  boundary pastes copied local file paths, and clipboard text for VT clients,
  without Enter. Console-key mode keeps its native Ctrl+V text/image behavior;
  with no text or files the key is forwarded so the client can read an image.
  For Claude, that fallback sends Alt+V, its native Windows image-paste shortcut;
  the agent reads the image itself. Codex's win32 key records carry the ASCII
  letter with Ctrl held, avoiding a second translation through the foreground
  window's keyboard layout.
  Pending clipboard reads are discarded after selection or controller replacement.

- xterm HTTP(S) links publish the source session id to the application host.
  The shell opens a saved native browser tab under the same project or ROOT;
  non-HTTP(S) and stale-session requests are rejected.
- `Send selected text` reads selection from the active WebView only. The browser-side host keeps a local `lastSelectedText` cache because moving focus to an application button can clear live selection before C# asks for it.
- `TerminalDisplayOutputFilter` preserves alternate screen and mouse-tracking sequences so agent TUIs can own their view and wheel scrolling. It strips display-side clear-scrollback (`ESC[3J`) and full terminal reset (`RIS`) sequences that break wrapper UX.
- Do not reintroduce transcript preload. Agent TUIs own resumed history, and prior transcript replay produced duplicated mixed frames.

## Settings UI

The right-side gear opens `SettingsWindow`, a form-based editor
(`src/Pact.App.Avalonia/Views/Settings/`) on Appearance. It also offers
terminal profiles, reviewers, review types, saved links, monitored sites,
saved prompts, and Git helpers. Project and ROOT tab editors open from the
corresponding row actions. Restore or remove paused projects from the Projects
menu. Recent directories appear in the directory picker.

Files edited through global Settings:

- `shell-profiles.json` (Launch profiles)
- `review-profiles.json` (Review profiles)
- `prompt-templates.json` (Prompt templates)
- `web-link-templates.json` (Web link templates)
- `web-monitor-rules.json` (Web monitoring rules)
- `scenarios.json` (Review types)
- `git-helpers.json` (Git helpers)
- `appearance.json` (Appearance)

For the file-backed sections, saves round-trip through a node-preserving JSON
pipeline: unknown properties and array entries the form doesn't recognize
survive a save untouched. Loading `scenarios.json` for the settings window
never reseeds or rewrites the file. "Save
section" writes only the active section's file and sets the status line to
`Saved <label> (N items).`; each section validates its own fields before
saving.

Web monitoring rules are evaluated only for web tabs with a loaded WebView host.
An unloaded tab can still show retained unread state from its snapshot. A tab
restored with a matching rule starts its WebView in the background and installs
the visibility override before loading the page. A matched hidden page keeps
updating because it is told it is visible (see
`WebAssets/backgroundVisibility.js` in [Architecture](architecture.md)); do not
remove it, or pages that pause while hidden never change for the monitor. A
loaded page uses the first matching enabled rule in file order. On restart, its
first observation is compared with the retained state for the same URL and rule.
A rule with a revision extractor can mark work completed while Pact was closed
as unread. An activity-only rule uses its first idle result as a new baseline.
If the startup checkpoint is unavailable, an eligible tab with matching
retained activity can resume in the background. Later navigations and
rule-fingerprint changes establish a fresh baseline. The monitor projects
`Activity -> Unread -> Paused ->
None` (the existing loading glyph temporarily hides that projection). The two
seeded TeamCity and GitLab examples are disabled and contain `CHANGE-ME-`
hostname markers; a rule with an unreplaced marker cannot be enabled. Use
**Test on current tab** against a loaded page before enabling a customized rule.

An event is suppressed and an existing unread is acknowledged only when the
page is selected and the Pact window is both visible and active. Retained unread
survives unload and a URL/rule-fingerprint rebaseline; acknowledgement persists
to its snapshot. Closing the tab, or reaching a confirmed stable URL with no
matching enabled rule, clears unread and removes the stale snapshot.
When a loaded page becomes the selected, visible page in the active window,
the coordinator forces its next DOM evaluation immediately so the presented
status cannot remain behind content that WebView has already refreshed. While
the page stays actively viewed its rule interval is additionally clamped to two
seconds: many sites only refresh their DOM once they become visible, so the
single immediate evaluation still reads the stale document, and the real change
would otherwise be observed one rule interval later — after the user has left
the tab, where it would be recorded as unread instead of seen.

The project row editor applies changes through diff-based
`MainWindowViewModel.UpdateProjectSettingsAsync` and
`UpdateSessionSettingsAsync`, which write changed fields against live runtime
state. Add and remove projects and sessions from the main window.

The ROOT row editors use the same live diff-based editing boundary for
terminal title, working directory, launch command, and resume command, plus web
page title and URL. Every ROOT terminal exposes its working directory,
including agent kinds. The row edit button deep-links directly to that ROOT
item.

The project tab and each session tab show a compact one-line read-only
`InfoLine` (id, status, timestamps for a project; id, kind, status for a
session) above the editable fields. A session's Working directory field is
hidden for visible agent-kind sessions (`Codex`/`Claude`/`Agy` —
`SessionSettingsItemViewModel.ShowWorkingDirectorySetting` is true only for
`Pwsh`/`Custom`), since those always run in the project's own directory;
validation skips the directory-exists check when the field is hidden. The
project's Sessions block is hidden when the project has no sessions
(`ProjectItemViewModel.HasSessions`).

The prompt template form labels `sendByDefault` as "Auto-submit". It
controls whether a manual prompt action sends Enter after inserting the text.
Multiline editors wrap text. The prompt body also grows to fill the available
height. The directory picker displays up to 20 deduplicated recent directories.

Each settings section has a help topic in
`Pact.Presentation.Settings.SettingsHelpContent`. A single "?" button in the
section header opens `SettingsHelpWindow`, a small read-only modal showing that
section's `(Title, Body)` as plain wrapped text. The English bodies in
`SettingsHelpContent` are the runtime source; `docs/help/en/*.md` mirrors them
for translators, and `docs/help/ru/*.md` contains Russian translations. The
documentation files are not read by the app.

Other window behavior: "Open raw JSON" opens the active section's underlying
file in the OS-associated external editor (prompting to save first if the
section is dirty). "Revert" discards in-progress edits and reloads the active
section from disk or, for Projects, from live runtime state after confirming
discard when dirty. Ctrl+S saves the active section; Esc closes the window;
switching sections or closing with unsaved changes prompts to discard.

Two card buttons deep-link into this window: the project card's ✎ opens that
project's Projects tab; the terminal card's ✎ opens the full session editor
with that session selected and the Title field focused. After a settings save,
`MainWindow.ReloadExternalSettingsAsync` rebuilds
`ExternalGitHelperResolver` and clears cached git-panel view models, so
git-helper and project `RootPath` edits take effect without an app restart.
External raw edits to `projects.json` are applied on the next app start.

## Project/Workspace Model

The UI still uses some workspace language internally and in services, but persisted state is project-centered:

- `ProjectRecord` includes project status, active item id, notes, `GitLabRepoId`, `TeamCityProjectId`, nested `SessionRecord[]`, and nested `WebPageRecord[]`.
- `ProjectRecord.NotesTab` is legacy selection metadata. Its visibility no longer controls Notes, whose body remains under `Settings/Notes`.
- Project Markdown files are discovered from `RootPath`; the selected Docs file is restored through the startup checkpoint.
- Pausing a project closes its sessions and marks the project paused.
- Pausing or closing a project, pausing a ROOT terminal, closing a live terminal
  tab, or closing Pact prompts only when the affected session has a live runtime
  controller. Saved `Running`/`Starting` status alone is not confirmation
  evidence.
- Restoring uses per-session `ResumeCommand` when available; otherwise it falls back through shell profile resume templates. New profile sessions store the profile `resumeCommandTemplate` immediately, and graceful shutdown later replaces it with a concrete resume id when capture succeeds. A template without an id still launches for Codex and Claude, leaving the agent showing its conversation picker, so a session whose id was never captured stays recoverable.
- Web pages are project items restored from their saved resume/current URL. Prompt targets and review participants are terminal sessions.
- Switching selected sessions does not stop the previous session.

## ROOT tabs

Clicking the ROOT header opens the global project dashboard. Its cards show
open projects, live agent sessions with existing status indicators, and unique
uncommitted Git paths (staged, unstaged and untracked). Project, agent and
Changes actions use the normal selection paths. The ROOT expander and add
buttons are independent. The dashboard has no project, Notes or Git ownership.

The existing paused-project collection and recent directory history appear as
two linear lists beneath active cards. History excludes active/paused roots
with normalized case-insensitive identity. Restore uses the existing project
resume operation; opening a recent folder creates/reuses a project and opens
Overview without starting an agent. History reads are scoped to visible Dashboard
entries and membership changes; stale reads cannot publish after hiding or
replace a newer read.

Closing the current project terminal/browser returns to Overview; closing the
current ROOT tab or closing/pausing the shown project returns to the dashboard.
Background close/pause leaves the current screen. Project-pause resume capture
does not take over presentation; shutdown keeps its existing capture display.
The dashboard is checkpointed explicitly. With no valid saved selection startup
shows it without starting a terminal solely from a saved ActiveItemId.

The expanded `ROOT` section is a separate, collapsible tree above uppercase
`PROJECTS`. Its `+` and `@` actions use the same launch-profile and web-link
menus as project cards, but ROOT items are stored in `root-tabs.json` and never
acquire a fake project id. A new ROOT terminal uses the existing Windows user
profile directory as its initial working directory.

Both `@` menus end with `Custom URL...`, which accepts an exact absolute HTTP(S)
address. Terminal and browser rows can be reordered by drag-and-drop only
within the same type and owner; the saved order is updated before the tree is
changed, and failed persistence leaves the visible order untouched.

ROOT has no group pause or close. Each ROOT terminal or browser page has its own
Pause/Resume action. Pausing captures a terminal resume command and stops its
runtime, or unloads the browser host while retaining its monitoring snapshot.
The selected row remains selected and the center shows `Paused`. Selecting a
paused row only selects it; it never resumes it. Only the explicit Resume
button restarts or reloads the item.

ROOT terminals are valid manual quick-action, prompt, send-selection, and
selection-action targets while unpaused. Reviews, Git actions, Markdown, and
Notes are scoped to a project.

## Git Helper Popup

Git repository projects show a `⎇` button on the project card. The popup reads repository state with headless `git` child processes in the project root, never through agent terminal sessions. It shows remote, branch, ahead/behind, working-tree counters, a persistent streaming operation log, common git actions, a rebase-onto-master helper scenario, and conflict resolve/abort actions. The popup stays open while an action-owned modal dialog collects options, so the same operation log remains visible when the command starts.

External GUI helpers such as TortoiseGit are declared in `git-helpers.json` as executable probes plus argument templates. Unresolved helpers are hidden; Resolve falls back to `git mergetool -y` when no configured helper provides a resolve action.

Terminal resize delivery is a shared, agent-independent contract. The browser host
fits the visible xterm and publishes its positive cell dimensions; each live
`TerminalController` serializes backend resize calls and only the newest request may
publish the viewport. Automated coverage exercises the JavaScript bridge, rapid
WebView events, superseded controller requests, and an exact `101x37` boundary in the
real bundled ConPTY.

## Known Caveats

- Hermes still redraws/scales awkwardly during resize even when Pact's xterm
  and bundled ConPTY reach the correct final dimensions. Do not describe
  deterministic delivery as Hermes rendering parity.
- The terminal compatibility layer is pragmatic, not perfect Windows Terminal parity.
- Browser-cache cleanup is intentionally profile-API based; do not replace it with raw Chromium filesystem deletion.

## Useful Verification Commands

The ordinary Avalonia test suite needs Node.js 22+ on `PATH` for the
terminal-host behavior checks; it does not need an npm install.

```powershell
node --version
dotnet restore Pact.slnx --disable-parallel --locked-mode
dotnet build Pact.slnx --no-restore -m:2 -nr:false -v q -p:BuildInParallel=false
dotnet test tests/Pact.Core.Tests/Pact.Core.Tests.csproj --no-build --no-restore -m:1 -nr:false -- NUnit.NumberOfTestWorkers=2
pwsh -NoProfile -File tools/Test-WorkflowContracts.ps1
```

When using `BaseOutputPath` for test/build isolation, write under `.tmp` and remove `.tmp` only after verifying the resolved path is inside the workspace.

## Documentation Map

- [Documentation index](README.md)
- [English user guide](guide/en/README.md)
- [Russian user guide](guide/ru/README.md)
- [Architecture](architecture.md)
- [Configuration](configuration.md)
- [Development](development.md)
- [Release verification](release-verification.md)
- [Architecture decisions](adr/)
- [Current manual protocols](manual-tests/)
- [English settings help](help/en/README.md)
- [Russian settings help](help/ru/README.md)
