# Architecture

PACT:> Mission Control is a Windows-first Avalonia desktop application for
operating visible coding-agent terminal sessions. Avalonia is the only product
head.

## Dependency direction

```mermaid
flowchart LR
    App["Pact.App.Avalonia"] --> Presentation["Pact.Presentation"]
    App --> Infrastructure["Pact.Infrastructure"]
    App --> Core["Pact.Core"]
    Presentation --> Infrastructure
    Presentation --> Core
    Infrastructure --> Core
```

- `Pact.Core` contains records, state machines, validation, and other pure
  business rules.
- `Pact.Infrastructure` owns Windows and filesystem integration: ConPTY,
  settings stores, atomic writes, Git processes, and data-root housekeeping.
- `Pact.Presentation` owns UI-neutral orchestration, runtime coordinators, and
  view models.
- `Pact.App.Avalonia` composes the application and adapts Avalonia, native
  WebView2, and Windows UI boundaries.

Dependencies point inward as shown. Core never depends on Presentation,
Infrastructure, or the application head.

## Terminal and WebView boundaries

Each live terminal session owns one `TerminalController`, one bundled ConPTY
backend, and one xterm.js instance. Selecting another session changes which
xterm instance is presented; it does not stop background processes or rebuild
their terminal state. Prompt actions and review triggers always target these already
live, user-visible sessions. The application is not a headless API proxy for
subscription TUI tools.

The Avalonia host communicates with the local xterm page through native
WebView2. Browser tabs use separate native WebView2 controllers. Loaded hidden
terminal and browser pages remain operational: the WebView2 environment adds
`--disable-background-timer-throttling`,
`--disable-renderer-backgrounding`, and
`--disable-backgrounding-occluded-windows`. This is deliberate because
background terminal output and web monitoring must continue while another tab
is selected. The tradeoff is higher CPU, memory, and power use than allowing
Chromium to suspend hidden content.

Those arguments do not change what a page is told: a hidden browser tab's
WebView2 controller is invisible, so the page sees `document.hidden` and gets no
animation frames, and pages such as TeamCity then pause their live updates.
A hidden browser pane keeps its native host container attached to the window,
so a restored tab can create its WebView2 adapter without opening the pane.
When the initial address matches an enabled monitoring rule,
`WebMonitorCoordinator` requests background execution before navigation. The
host waits for its adapter and installs `WebAssets/backgroundVisibility.js`
before loading the document. The confirmed address still determines the rule
after a redirect or later navigation. A confirmed address without a rule gets
its real visibility back, and the next monitor pass retries a failed change.
The script reports the document as visible, withholds transitions to hidden,
and runs pending animation-frame callbacks on a timer while the tab is hidden.

The frame wrapper covers requests made after installation. Enabling monitoring
on an already-hidden loaded page cannot recover a native frame request queued
before installation; show the page once or reload it to start that loop through
the wrapper. The native probe verifies continued frame delivery and the
Activity-to-Unread transition on a monitored page that starts hidden and has
never been presented.

Terminal screen and viewport facts cross into C# as immutable snapshots. Screen
snapshots retain physical rows/wrapping and UTF-16 Dim ranges from the bottom 15
xterm rows, alongside the existing logical-text projection. The browser captures
agent-neutral cell metadata; Core profiles recognize composer boundaries and
distinguish dim suggestions from ordinary drafts. Uncaptured or invalid styling
remains unknown. Work state and composer contents stay independent. A working
agent repaints too often for the screen to settle, so while it repaints the
browser also posts an unsettled snapshot at most once a second: it may show the
agent busy and, when the whole composer frame is recognized, what the composer
holds, but never that work finished. Enter clears the composer fact until a
newer frame shows it.
Runtime coordinators serialize mutable session ownership, and UI-facing
projections cross an explicit UI dispatcher. Every write to a session's
terminal goes through `SessionRuntimeCoordinator` as one exclusive input unit
per session, run in queue order, so a paste and its Enter are never split by
another writer. Enter and Esc are encoded once, by `AgentKeyEncoder`, from the
session's agent kind and win32-input-mode state; the status engine uses the
same encoder to recognize a submit. A prompt delivery
(`SessionRuntimeCoordinator.DeliverPromptAsync`, the one sender for manual
actions, MCP, Pact notices, and review triggers) also holds a per-session delivery
gate for its whole cycle, so two programmatic senders never interleave; typed
input does not wait for it. The delivery confirms itself from
`ITerminalWebViewHost.CaptureScreenAsync`, a capture taken after pending output
has rendered and classified with the session's profile. Terminal output is batched before
the WebView boundary; resize requests are serialized and only the newest
request may publish a viewport.

The right panel's selected-tab details are an event-driven projection of those
existing runtime facts. Terminal details use classifier verdict, composer and
content-free structural composer evidence, activity, viewport, and lifecycle metadata; web details use the
saved resume URL plus the live monitor registration, matched rule, observation,
schedule, navigation, unread, and sanitized failure metadata. The projection
does not expose or persist a raw terminal-screen snapshot. External process
metrics have a separate, default-off Appearance preference. While both that
preference and selected-tab details are visible, the Windows infrastructure
reader samples either the selected live terminal's root PID and descendants or
an already-loaded selected WebView2 host. An in-memory UI monitor converts
cumulative processor time into machine-normalized CPU over two-second samples
and publishes combined working set and process count. WebView2 extended process
information attributes renderers exclusively rooted at the selected main frame
to the page; browser, GPU, utility, and renderers shared across root frames are
reported separately as shared runtime. Renderers belonging only to other tabs
are excluded. Switching away, hiding details, disabling the preference, or
losing the live host/PID stops the corresponding poller. Paused web tabs are
never loaded or resumed for metrics.

See [Bundled ConPTY](adr/0002-bundled-conpty.md) and
[Native WebView2 with xterm.js](adr/0006-native-webview2-and-xterm.md).

## Agent control boundary

Qualified terminal launch profiles receive an ephemeral per-session token and
the loopback-only MCP endpoint address. The token identifies the calling live
session, so notes and browser actions stay under that session's project or
ROOT owner. Tokens are revoked on stop, exit, and restart; endpoint shutdown
stops admission and drains accepted requests before terminal and WebView
resources are disposed.

At startup Pact atomically publishes its short agent guidance as owner-managed,
disposable Markdown under `Temp/Retained/PactSkills`. Launch composition adds a
conditional pointer, never the miniskill bodies, after selecting the direct
process or PowerShell route. Arguments remain structured until that point:
direct launches use Win32 argument quoting, while PowerShell launches use an
encoded script and literal argument array so spaces, dollar signs, backticks,
and other path metacharacters survive unchanged. Claude receives the pointer
through `--append-system-prompt`; Codex receives an invocation-level
`developer_instructions` override. This applies to ordinary, ROOT, reviewer,
restart, and resume launches. When agent control is disabled the pointer names
only the common guidance; when enabled it also names the MCP guidance and the
session receives the endpoint carriers. A publication failure is diagnostic
only: MCP injection continues, but Pact omits pointers to files it did not
confirm as published. Retained Markdown contains no endpoint or credential.

Antigravity CLI discovers Pact through an additional workspace supplied by
`--add-dir` on every start and resume. Its path under `Temp/Session` is stable
for a Pact session ID. This directory owns a short `AGENTS.md` pointer and
`.agents/mcp_config.json`. Agy sends header placeholders literally, so this
file contains the live bearer token. Revoke the token before removing these
files on exit, stop, restart, or launch failure. Startup housekeeping clears
abandoned session staging. Neither project nor global agent files are changed.
The reviewer uses the same launcher and turn protocol as other agents.

The ordinary endpoint exposes only owner-scoped, UI-equivalent actions:
read/append project Notes, revision-safely replace their complete text, create
a browser tab, and request a file-first review. ROOT callers have no project
Notes. It does not create a headless agent execution path or modify global
Codex or Claude configuration.
`Settings/review-profiles.json` owns reviewer commands; agent-kind launch
argument templates remain code-owned and shared with normal session launch.

The HTTP MCP transport advertises `tools.listChanged=true`. An authenticated
GET opens the server-sent-event notification channel, while JSON-RPC requests
remain authenticated POSTs. Initialize responses issue an opaque
`Mcp-Session-Id` bound to the bearer credential; supplied ids are validated
before routing. Claude's authenticated GET without that session header remains
accepted for client compatibility. After a Settings reload, a change to the
live review-template-id or review-profile-id set publishes
`notifications/tools/list_changed`, allowing connected ordinary sessions to
re-list tools without a terminal restart. There is no settings file watcher,
and display text, commands, ordering, and unrelated settings do not change the
tool catalog. The orchestrator uses a separate fixed catalog and receives no
such notification.

The current desktop composition hides Hermes sessions and leaves the
orchestrator disabled. Existing settings and session records stay on disk.
The retained implementation uses a single pinned tier above ROOT. Its durable
credential exposes a separate cross-session MCP catalog for reading workspace,
session, screen, usage, and active-review state (participants, iteration, whose
turn, log file). It can submit prompts to already-live sessions.

The orchestrator has no project ownership, but its bounded resource tools can
read/append or revision-safely replace Notes for running projects. It can list
active and paused web tabs under running projects and ROOT, resume a tab in the
background without selecting it, and read an already-active host's live
`documentElement` HTML in bounded UTF-16 fragments. Paused projects are
excluded. There is no orchestrator Git, project Markdown/document, arbitrary
JavaScript, or review-start tool. Ordinary session credentials cannot
enumerate or invoke this catalog. The pinned row uses the same selected-terminal
highlight as ordinary terminal rows. Stable terminal screens, extracted last
messages are retained in memory only.

## Projects, documents, and storage

`Settings/projects.json` owns project state and nested saved terminal and web
sessions. Project Markdown files remain in their repositories; Pact-owned
notes live under `Settings/Notes`. Project boards live under `Settings/Boards`,
one JSON per normalized `ProjectNoteFileKey`, outside the repository.

`Settings/skill-sources.json` lists catalog inputs. `Settings/skill-installations.json`
records the source, revision and file hashes for managed installations in the
user skills directory. Local Git updates read a tracked upstream through a
disposable repository under `Temp/SkillCatalog`. The original checkout and
its tracking references remain under the user's control.

`Settings/Skills` holds Pact's Codex project visibility rules and receipts for
directory connections created by Pact. At terminal creation the launcher
combines Codex project choices with the profile's current native rules.
Claude project choices use the project's native local settings file.
Source and individual availability policies live under `Settings/Skills/Policies`.
The mapping editor previews affected profiles and files before applying the
batch. Folder policies are stored separately from exact project policies,
including when both scopes point at the same directory. On launch, Pact
checks the project, ancestors of the terminal working directory from nearest
to farthest, then profile defaults. At each scope an individual skill rule
takes precedence over its source rule. Source rules cover newly discovered
packages. Saving a folder policy leaves descendant repositories untouched.
Shared native profiles
are identified by configuration path. An explicit native configuration
directory travels with the saved session for subsequent starts and resumes.

`Settings/mcp-catalog.json` stores Pact-registered streamable HTTP and stdio
definitions and availability rules for catalog IDs and native server names.
A rule belongs to a launch profile ID and agent kind. Exact project rules take
precedence over folder rules, which are checked from the session's working
directory up to its ancestors. The profile default is the fallback. The editor
previews affected profiles and atomically replaces this file after Apply.
Catalog browsing and launch leave native files untouched. Explicit catalog
maintenance previews and applies edits to the selected native files. Sharing
copies a declaration under its original name to the destination profiles'
user configuration. The catalog's public preview contains file paths only.
Header and environment values in the declaration go directly to the native
configuration instead of the Pact catalog. OAuth state stays with its agent.

At process start Pact appends Codex config flags or points Claude's
`--mcp-config` at an immutable document under `Temp/Session/McpCatalog`.
Both use `pact_catalog_` server names. The same launch can carry the
independent Pact agent-control connection. Native availability uses Codex
config overrides or a Claude session deny list merged into the launch settings.
Pact-owned entries carry environment variable names for credentials.
Authentication, native policy and package updates belong to the agent or the
server's own installation.

### Project Board

`Pact.Core.Boards` owns immutable snapshots, commands, limits and transitions.
`ProjectBoardStore` serializes each read-modify-write and uses `AtomicFileWriter`;
corrupt or unknown-schema JSON is reported without replacement. Card revisions
cover editable fields and a monotonic version; order revisions cover active
membership/order/status and a separate version. Comments invalidate neither.
Disk revisions hash raw bytes and are not persisted fields.

`MainWindowViewModel` caches one `ProjectBoardWorkspace` by normalized root key,
independently of whether Board has ever been opened. The native view and the
ordinary project MCP dispatcher share this owner. UI updates pass through the
UI dispatcher. The text editor retains local fields and rebases unrelated
changes; a same-field conflict keeps the buffer for explicit reload or save.
Leaving the surface, root changes and normal shutdown flush pending edits.

Eight Board MCP tools resolve ownership from the caller token. ROOT and the
orchestrator cannot use them. Assignment resolves only a session of the same
project; it never launches or prompts that session. `take_next` atomically claims
the first Ready using the displayed order revision. Empty Ready does nothing.
Board has no dependency on agent reports, terminal busy/idle, or Jira APIs.

Markdown previews use the official `Markdown.Avalonia` renderer and its native
Avalonia controls, without a browser surface. The package and its transitive
rendering dependencies are pinned by the central package version and lock files.

`AttentionFeedViewModel` projects existing terminal, browser and review indicators
across running projects, ROOT and the enabled orchestrator. It observes current
owner membership and detaches removed sources; it has no journal, storage or
poller. `AttentionFeedView` is a separate, relocatable view currently hosted below
Settings in the right panel. In auto-hide mode the edge tab mirrors the same
feed across sessions. Opening it leaves each entry pending until its ordinary
acknowledgement. Navigation revalidates the captured owner/target,
uses ordinary tab activation and then reveals its tree row without selecting it
again. Existing tab visibility and review acknowledgement rules clear automatic
attention. A separate `SessionRecord.IsMarkedForLater` bookmark (or the singular
orchestrator setting) remains until the user toggles it off with a double-click.
It never changes classifier state, and appears alongside other attention reasons.

`Settings/root-tabs.json` separately owns project-independent terminal and web
tabs, their last selected item, and explicit per-item pause state. ROOT is not a
sentinel project: it has no project close/pause lifecycle, Git panel, documents,
notes, or reviews. Its unpaused terminals may still participate in
manual prompt and selection actions.

The ROOT header also selects the global dashboard, an explicit
`PresentedSurface.Dashboard` without project ownership. `RootDashboardViewModel`
projects open projects and their actually live agent sessions; statuses remain
owned by the existing session models. While visible it reconciles lightweight
Git status every five seconds with at most two concurrent reads, without diffs
or line totals. Leaving invalidates pending publications and stops scheduling.
Closing the selected project tab returns to Overview; removing the current
project or ROOT tab returns to the dashboard. Background removals preserve the
shown context. Shell navigation intent is independent of transient presentation
changes and guards completion of destructive operations.

`Settings/agent-control.json` owns the fixed loopback endpoint port.
`Settings/orchestrator.json` owns the singular slot, its durable credential,
launch command, lock/unlock prompts, and the two opt-in switches. Provisioning
writes the same endpoint and credential into the dedicated Hermes profile
`.env`; no global Codex or Claude configuration is changed.

`Settings/appearance.json` owns the theme and whether selected-tab details are
shown. The form editor preserves unknown JSON fields so future appearance
options can coexist with older application versions.

Terminal and browser order is persisted inside each owning project or ROOT
record. Reordering never transfers ownership or mixes terminal and browser
groups. Terminal HTTP(S) link activation crosses the terminal host boundary as
a session-scoped event; the shell creates a saved browser page under that
session's existing project or ROOT owner.

Editable documents expose one immutable persistence projection:

- `Clean` — the current buffer is persisted;
- `Dirty` — local changes are waiting to be saved;
- `Saving` — persistence is in progress;
- `Conflict` — disk changed since the local revision;
- `Failed` — the last save failed and local edits remain retryable.

The data root is `%APPDATA%/Pact` unless `--data-root <absolute-path>` is
supplied. It has exactly four top-level directories:

- `Settings` — durable JSON and notes;
- `WebView` — shared WebView2 user data;
- `Logs` — bounded disposable logs;
- `Temp` — session staging and owner-managed disposable snapshots.

The process lease is a named operating-system mutex derived from the normalized
data-root path. No lock file is stored under `Settings` or elsewhere in the
profile.

## Agent reviews

An agent asks another agent to review its work over MCP; `ReviewRelay`
(Presentation) runs the review and owns its state. A session takes part in at
most one active review, so the session token alone identifies it. The relay
reserves the author before any await, creates the reviewer as a visible but
unselected tab of the author's project, starts it, and waits for readiness;
closing either tab, its process exiting or Pact shutting down while the
reviewer starts ends the review before the first turn.

Turns pass through Pact, never through files. `ReviewConversation` (Core) holds
the turn rules: the reviewer goes first; a reviewer answer either approves
(`approved: true`, Completed) or hands the turn to the author; an author answer
starts the next iteration or, at the limit, ends the review as
MaxIterationsReached. Each turn has an id; a retried submit of an accepted turn
returns its stored result and relays nothing, even after the end. Agents pull
their turn with `pact_get_review_turn`, which returns Pact's turn instructions,
the other side's last answer verbatim as `previousTurn`, and the `turnId`.
They hand it back with `pact_submit_review_turn`. `Settings/scenarios.json`
defines each review's opening criteria, default strictness, and any saved round limit.
`ReviewMessageRenderer` includes those criteria in the reviewer's first turn.
The request may override the mode with `strict` and the limit with `maxIterations`.
New review types default to strict approval and five iterations.

The side whose turn it is gets a trigger typed into its terminal through
`DeliverPromptAsync`. Before either side reads MCP instructions, that trigger
requests the complete receive/submit exchange for all iterations, including
target-relevant code/documentation findings to the other participant in this
review, without a separate confirmation for every reply. It instructs an agent
not to submit when the review ended or no turn is assigned. The built-in
user-sent Request review prompt also explicitly authorizes that scoped exchange;
existing saved or customized prompt templates are preserved.
A trigger belongs to its turn: accepting the
turn's answer, or ending the review, cancels the trigger and waits for its
delivery to finish before anything is relayed, so a trigger never arrives after
its turn moved on. A delivery that wrote nothing (a question was pending, or the
session was not running) is retried when the session's status next says it can
take a prompt; one that wrote anything is never retyped, since the agent can
always pull its turn. Nothing is locked: the user can type into either tab.

When a turn notification fails or its delivery is unconfirmed, both participants
show `Review needs attention` with a danger-colored badge and recovery guidance.
The project row also shows attention, so a collapsed project cannot hide the warning.
The turn stays available for manual continuation; a possible write is never
repasted. Fetching that turn with `pact_get_review_turn` by its owning participant
acknowledges the notification and clears attention, including a late delivery
failure. A waiting participant's poll does not acknowledge the other side's turn.
The issue is an in-memory part of the existing review summary, not a journal or
terminal transcript.

Every review keeps a Markdown log in `.pact/reviews/` of the author's project
(header, each accepted turn as submitted, footer), appended after each turn;
`.pact/.gitignore` ignores the folder. On Completed or MaxIterationsReached the
reviewer tab closes the way the user would close it; on Failed or Aborted it
stays. A finished journal appears in the attention feed without a Windows
notification. View opens the journal in Review logs and clears its card.
Close clears the card and keeps the journal. Pact tells the author with a last
trigger when the author is still participating. Shutdown skips these actions.
Unread from work submitted by an automatic review trigger stays on the terminal
row for the current run. This also covers continuations that start without a
new submission. Ordinary replies still reach the attention feed and survive a
restart, including replies in a tab that is taking part in a review.
Finished review cards live in memory, and their journals remain available under
Review logs after restart.
Input requests and failures still reach the attention feed. Pausing or closing a project ends
the reviews its sessions take part in. Startup removes `.pact-reviews`
directories left by older versions; generic `.reviews` directories are never
owned by Pact.

The trigger uses the same delivery as every other prompt. The paste is
bracketed, or, for a client that captures the mouse, a clipboard paste the
client makes itself on a right click. Pact excludes any temporary text from
clipboard history and sync and restores the prior formats only while its
offer is current. When the clipboard cannot safely be saved, Pact uses a
bracketed paste. A left click at the end of the
composer draft clears a history selection before the right click. Enter waits
until the output shows the paste. Only a pending question refuses a write; a busy agent queues the
trigger, and text already in the composer does not block it. Codex and Claude
distinguish composer suggestions and drafts using captured Dim metadata and
structural boundaries; text-only or incomplete observations remain unknown.
On every launch, Pact watches stable startup screens for a recognized folder-trust
dialog and answers it with at most one Enter per process. Reviewer startup also
handles Codex's agent-center version of the dialog. When Claude starts a reviewer
with the exit option selected, Pact moves down once and waits for a stable screen
showing the trust option selected before confirming. These reviewer-specific
actions stop after keyboard input. Claude's folder-trust options are handled
automatically only for a reviewer. Both agents recognize a selection cursor
beside an option, including ASCII arrows, chevrons and right-pointing triangles.
An ambiguous selection requires user input. Review readiness waits within one bounded
budget for first output, the settle delay, and trust handling.
Readiness requires a stable screen with the
classifier verdict `Done` or an empty composer recognized on that settled screen
(a fresh agent shows no completion marker; a repainting frame does not count),
and no activity or question; composer content does not
determine activity. Each launch starts without the previous process's
readiness evidence. A fresh capture
is checked for a question immediately before Enter. Delivery is confirmed only
when a fresh capture after Enter shows an empty composer; Pact's own Enter is
never evidence. If a capture still shows the text, Pact repeats Enter once; it
never pastes twice. Sessions whose profile reads no composer (PowerShell,
custom commands) end as submitted once the paste showed and Enter was written.

Bounded application logs retain metadata-only review facts: start, readiness,
each trigger delivery outcome and whether anything was written, each accepted
turn and the end state. They never include prompt, answer, status-line, or
terminal-screen text.

## Update and soft-restart boundary

The process-wide update coordinator checks only the fixed public GitHub
repository's stable `vMAJOR.MINOR.PATCH` releases. It checks at startup and then
hourly, honors GitHub rate-limit reset time, and never downloads an asset until
the user accepts the release offer. Downloaded Setup and checksum assets are
bounded, streamed, verified, and atomically staged below
`Temp/Retained/Updates`; update state is not durable product configuration.

Applying an update uses the same restoration overlay as the diagnostic soft
restart. The shell captures only live tab identities, selection, unread state,
and available agent resume data, then writes a one-time ticket at the path
derived from a cryptographic restart id. Active terminal work, any active or
paused review, or begun shutdown blocks handoff. Safety is checked again after
the updater copy and ticket are ready; only a successfully started helper may
enter the confirmed graceful-shutdown path.

`Pact.Updater.exe` is copied out of the installation before launch. It waits for
the source Pact process and then requires both `Pact.App.Avalonia.exe` and
`conpty/OpenConsole.exe` to accept exclusive read/write opens in the same poll
iteration. Setup receives the running executable's parent through an explicit
`/DIR`, never a compiled-in assumption about the installation directory. The
installer disables its implicit previous-directory override; its code-backed
interactive default reads the current-user AppId `InstallLocation` and falls
back to `%LOCALAPPDATA%\Programs\Pact Mission Control`. The helper forbids
Windows restart, records one terminal outcome in the same ticket, deletes the
staged Setup, and relaunches the exact Pact path.

Update restoration consumes only the ticket derived from the supplied restart id
and does so once. Ordinary startup uses `Settings/session-state.json`; a valid
update ticket takes precedence. Both use `SessionRestorationState` and the same
restorer. The checkpoint contains only runtime ids, global selection (including
the project screen tab and selected Markdown path), terminal
unread ids, and orchestrator running intent. Event-driven writes are serialized
and skip equal projections. Startup holds writes until restoration completes;
shutdown freezes and flushes the checkpoint before resume capture or stopping
processes can change selection and lifecycle state. Unexpected exits recover the
last complete atomic checkpoint. Busy, questions, readiness and composer facts
always require fresh screen evidence; no terminal text is persisted.

Persisted tabs remain the durable base; the overlay starts the
previously active terminal and browser set, restores unread markers and
selection, and starts the orchestrator through its separate provisioned path.
An agent terminal with both its command template and an extracted id resumes
that conversation; with the template alone it resumes into the agent's own
conversation picker. Without a usable template it cold-starts and the bounded
summary reports that fallback rather than omitting the tab. Paused tabs remain paused. A failed Setup
uses `UpdateNotApplied`, allowing the previous executable to consume the same
snapshot and report the sanitized failure category.

## Lifetime ownership

The application bootstrap owns startup cancellation and the close-during-start
boundary. The shell controller owns terminal/session shutdown; runtime
coordinators own their controllers; dependency injection owns registered
singletons such as web monitoring. Shutdown drains observed event tasks,
aborts active reviews, flushes documents, captures agent resume commands under one
shared deadline, stops session backends, disposes WebViews, and finally
releases the data-root mutex.

The shell controller composes and routes; subsystems it used to hold live in
their own App-layer classes, each given only the services and delegates it
uses. `AgentControlToolRouter` sends each MCP request to the session or
orchestrator tool set (`SessionTools`, `OrchestratorTools` in Presentation),
where each tool's name, description, schema, argument parsing and dispatcher call
live in one `AgentControlTool`; listing reads settings snapshots
(`ScenarioDefinitionsSnapshot`, `ReviewProfileProvider.Current`) and never waits
for the UI thread. `SessionLauncher` starts session
processes: the launch command and MCP injection for regular sessions, and one
`StartProcessAsync` core that wires output, submit, input and viewport handlers
for every process, the orchestrator included. `OrchestratorSupervisor` owns
the orchestrator slot's settings, start, stop, restart policy and workstation
lock prompts. `ReviewRelay` (Presentation) runs agent-requested reviews: it
starts the reviewer as a visible unselected tab, hands turns between the two
agents over MCP (`pact_get_review_turn`, `pact_submit_review_turn`), nudges the
side whose turn it is with a short trigger, keeps `.pact/reviews/*.md` and opens
it in Docs when the review ends; `ReviewRelayHost` gives it the shell
operations. `ResumeCaptureService` captures resume commands
before sessions stop.

What the center pane shows is one `PresentedSurface` value on the shell
controller: a terminal, a paused ROOT item, a project screen, the browser, or nothing. The controller assigns it whole, and the terminal case
also carries its loading state and a focus request that waits for loading to
clear, so showing anything else drops both. `MainWindow` draws the panes from
that value through `CenterPaneVisibility`. Selection stays in the view model.

`ProjectScreenViewModel` presents Overview, Board, Docs, Changes and Review logs. Its
documents come from the existing project-root cache in `MainWindowViewModel`:
Overview embeds the same Notes document that MCP edits; Docs uses its Markdown
tree and revision-aware editor. Pending document navigation is invalidated on
selection changes and owner departure. `WindowsInstalledIdeService` is one
DI-owned service shared by projects; discovery and icon bytes are cached in
memory, while each launch resolves the currently presented project root.
Project links remain in `ProjectRecord.Links` and open through existing browser
navigation. Active review rows project the relay, without separate polling.

`GitWorkingTreeReader` also implements `IGitCommitReader`, using the same runner
and diff parser to read immutable commit objects. `ProjectChangesViewModel`
keeps live working-tree facts separately from the selected display source;
source/file generations reject stale reads. The picker owns only bounded
history pages and ref resolution. Historical `ShownDiff` and remark anchors
carry target SHA, first-parent base and original rename path. The existing
remark book/file keeps project-wide ids, discovery, sending and cleanup. Only
row markers and per-file counts follow the displayed source. Historical placement uses the captured revision line,
never disk or current HEAD. No additional history store or poller is involved.
`IGitComparisonReader` reads arbitrary immutable base/target pairs.
`IGitReviewReader` resolves Uncommitted, Unmerged and Unpushed checkpoints and
reads net base-versus-local changes, including nonignored untracked paths without
altering the index. Actual HEAD and comparison base remain separate. Changes
keeps three live summaries independently of its Scope / FixedLocalBase /
HistoricalCommit display source. Source/file/ref generations reserve navigation
intent across awaits. One existing observer updates summaries; a generalized
editor lease holds local display content without stopping those summaries.
Historical commits retain first-parent metadata; reopening a local remark fixes
its captured base while reading live disk. All local row marks require base
identity. Off-diff Old placement validates the captured Git blob instead of HEAD.
The explicit review Pull uses the Git panel's existing operation gate, runner,
bounded log and refresh path, with a fresh clean-tree/operation check and fixed
`pull --rebase --no-autostash` arguments. Ordinary configurable Pull is unchanged.

## Non-goals

- A cross-platform product head.
- A hidden or headless agent API.
- Durable terminal transcripts.
- Windows Terminal rendering parity.
