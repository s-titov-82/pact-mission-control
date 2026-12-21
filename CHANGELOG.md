# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project uses [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [0.5.1] - 2026-12-21

### Added

- An hourglass in the session tree and dashboard shows when Antigravity
  or Claude is waiting for background tasks or subagents. The status shows
  how many are still running.

### Fixed

- Automatic terminal replies during startup no longer count as typing
  and block a reviewer's folder confirmation.
- Antigravity, Claude and Codex reviewers now recognize folder trust
  even when the CLI displays additional status text below the menu.
- Antigravity sessions stay busy while timestamped commands are running
  below the prompt. Queued prompts wait for those commands to finish.
- Pact recognizes more variations of keyboard hints and permission menus
  in Codex, Claude and Antigravity and distinguishes numbered drafts from
  permission requests.

## [0.5.0] - 2026-12-19

### Added

- Try Pact on **Ubuntu x64** with a Debian package or portable archive.
  The desktop preview includes Bash terminals, WebKitGTK tabs, desktop
  notifications and conversation transfer between Codex and Antigravity.

### Changed

- Codex sessions using Pact's built-in MCP server now approve its tools
  automatically for that session. Other MCP servers keep their own policies.
- Agy receives copies of Pact skills inside its session directory so it can
  read them without an extra folder permission prompt.

## [0.4.0] - 2026-12-18

### Added

- Run **Antigravity CLI (agy)** in a project or ROOT. Pact saves the
  conversation ID on exit and resumes each tab independently. Tabs show the
  current action and how many background agents are still working.
- Choose Agy as a reviewer, select a model from the installed CLI and track
  usage limits by model family. Pact handles the folder trust prompt for
  reviewer sessions only.
- Manage Agy skills and native MCP servers in the catalogs, including
  folder-specific rules. With agent control enabled, Pact allows its built-in
  MCP tools for the session and preserves your saved Agy permissions.
  An explicit `--settings` option takes precedence.
- Use **Transfer to another agent…** to copy a conversation between Agy,
  Claude and Codex. Both tabs keep their own history, file links and Pact
  connection. Agy transfers use the default local CLI project and have been
  tested with Antigravity CLI 1.6.0.

## [0.3.0] - 2026-12-16

### Added

- Choose **Transfer to another agent…** in the actions panel to continue a
  conversation in another Codex or Claude profile, including transfers between
  the two CLIs. The new tab opens in the same folder with a copy of the
  conversation, embedded images and **Agent files** links. Both tabs can
  continue independently. Tool calls, approval decisions and active reviews
  stay with the original session.
- From any **Agent files** preview, including text and Markdown, show the file
  in File Explorer, copy its full path or open it in the default Windows app.

### Changed

- Click the tab on the right edge to open the unpinned actions panel. Moving
  the pointer over the tab keeps the panel closed.
- Claude handles folder trust automatically only when Pact starts a reviewer.
  In a regular session you choose whether to trust the folder.

### Fixed

- Pact recognizes completed Codex turns when a long final answer follows the
  **Worked for** line. Reviewer startup recognizes more selection arrows and
  handles Claude's **No, exit** default and Codex's Agent Command Center menu.
- **Force close** stays responsive while Pact saves session state on shutdown.
- Opening an active monitored web tab clears its unread indicator even while
  monitoring continues.
- Windows reminders for the same session replace each other. Pact clears stale
  reminders and lets the current sound finish when another notification arrives.
- Editing a terminal profile ID keeps the advanced settings expanded.
- The **Agent files** scrollbar leaves the remove buttons accessible.

## [0.2.1] - 2026-11-25

### Added

- The MCP catalog lets you inspect, edit, enable, disable, and share native
  Codex and Claude server declarations, or add servers managed by Pact. Map
  servers by launch profile, project, or parent directory and review the changes
  before applying them.
- The Skills catalog can browse sources, link installed packages to update
  sources, preview updates, and manage shared installations. Map skills to
  launch profiles with project and folder overrides.
- Terminal profile diagnostics show the installed CLI version, runtime
  dependencies, skill directories, and whether a test session connects to
  Pact MCP.
- Configure terminal appearance, Windows attention notifications, and icons
  for agent and web tabs. The actions panel can hide along the window edge,
  and projects can be reordered in the tree.
- Delete individual board cards, clear the archive, or choose **Archive all**
  in the Done column to move completed cards and their comments into the
  archive together.

### Changed

- Settings group options by area and streamline project, session, and review
  editing. Paused projects are easier to reopen from the dashboard.
- Review turn notifications stay quiet during the exchange. The attention feed
  shows finished reviews and links to their results.

### Fixed

- Codex startup handles folder trust and leaves update prompts available for
  manual action. Terminal status detection is more reliable for Codex and after
  Claude compaction.
- Windows attention notifications avoid duplicates for the same session.
- Web tabs show errors correctly and restore monitoring after a restart.

## [0.1.16] - 2026-11-19

### Added

- Project cards on the ROOT dashboard show loaded browser tabs with active
  monitoring. Select a row to open its tab. The row disappears when the
  activity ends.

### Changed

- Changes groups files in a collapsible folder tree and remembers which
  folders are open as the file list refreshes.
- Uncommitted, Unmerged, and Unpushed label the file count separately from the
  line totals. Change counters use muted colors. The commit selector shows the
  aggregate and individual commits. Use the Uncommitted scope for local edits.

### Fixed

- Restored monitored tabs can show activity and report its completion while
  they remain in the background, even when the browser pane has never opened.
- The remarks cleanup button and its confirmation use English labels.

## [0.1.15] - 2026-11-19

### Added

- The project dashboard has a Board tab for tracking work from Backlog through
  Ready, In Progress, Verification, and Done. Drop a card on empty space in a
  column to place it last. Cards can hold Markdown descriptions, comments,
  Jira links, and a project session assignment.
- Project agents can update cards through Pact MCP. Taking the next task claims
  the first Ready card for the calling session in one operation. An empty Ready
  column leaves the board unchanged.
- Pact saves each project's board alongside its settings. Completed cards can
  be archived and restored to the Done column.

## [0.1.14] - 2026-11-18

### Fixed

- Ctrl+V pastes clipboard images in Codex without reinterpreting the shortcut
  through the foreground window's keyboard layout.
- Ctrl+V invokes Claude's native image paste when the clipboard contains no
  text or copied files. Text and copied file paths retain their existing paste behavior.
- Terminal input modes remain detectable when an escape sequence is split
  between output chunks.
- Claude subscription limits are decoded as UTF-8 when read from a background
  PowerShell process and recognized in either standard output or standard error.

## [0.1.13] - 2026-11-17

### Added

- ROOT opens a dashboard with active projects, agent states and uncommitted
  changes, plus quick restore/open actions for paused projects and recent folders.
- The attention feed collects unread replies, input requests and terminal or
  review delivery failures. Double-click a ready agent to toggle a persistent
  Read later bookmark. Active tabs, selection and unread markers survive restarts.
- Project Overview combines repository details, installed IDE launch buttons,
  project links and Notes. Docs and Review logs have dedicated project sections.
- Changes supports Uncommitted, Unmerged and Unpushed comparisons, commit history
  and SHA/ref selection, with Diff, Whole file and Rendered Markdown views.
- Review remarks attach to file lines and exact revisions, support replies from
  agents and resolution, and offer project-wide cleanup when the review is done.
- Agents can add session file links through Pact; the right panel lists them and
  opens a read-only preview over the terminal.
- Agents can exchange review turns through Pact's MCP review relay, with visible
  sessions, review participation indicators and retained review logs.

### Changed

- Notes and project documents use the shared source editor. Markdown links open
  inside Pact, and previews resolve project-relative links and images.
- Review launch prompts authorize the complete review exchange. Review delivery
  failures surface for attention instead of silently leaving a review waiting.
- Monitored browser pages keep updating while their tabs are hidden.
  When enabling monitoring on an already-hidden page, show it once or reload it
  so pre-existing animation loops can adopt the background frame wrapper.

### Fixed

- Automatic Codex starts suppress the startup update prompt so it cannot block
  reviews or restoration. Manual starts retain the configured update prompt.
- Quick actions return keyboard focus to the terminal, so Enter submits the
  inserted prompt instead of pressing the action button again.
- Empty HTTP error pages show their status, address and a Reload button. Server
  error pages with content remain visible.
- Clipboard operations preserve the client terminal's native text/image behavior
  and support pasting copied local file paths.
- Agent file previews fit their host pane and dismiss reliably with Escape or
  an outside click.
- Local SVG previews release their source file so it remains editable while the
  preview is open.

## [0.1.12] - 2026-10-01

### Added

- Selecting text with the mouse in Codex opens the selection actions popover
  again. Codex now copies its selection straight to the Windows clipboard, so
  Pact picks up a clipboard change right after the mouse release and opens the
  popover at that point.

### Fixed

- Typing and session switches no longer stall in bursts while a Codex session
  shows code: classifying its screen took up to half a second on the UI
  thread and now takes under a millisecond.
- Subscription usage is read off the UI thread, and scanning Codex session
  files no longer queries every file separately.
- Quick actions and other prompts set to submit now actually submit in Codex
  instead of leaving the text in the composer.
- Ctrl+U, Ctrl+K and other Ctrl+letter editing shortcuts work in Codex.
- Abandoned agent notification streams are released instead of accumulating
  for the life of the application, and the in-memory WebView diagnostic trace
  no longer grows without bound.

## [0.1.10] - 2026-09-30

### Added

- `Custom URL...` offers a copied address: when the clipboard holds exactly one
  absolute HTTP(S) address, the dialog opens with it filled in and the cursor at
  the end. Any other clipboard content leaves the field empty as before.

### Fixed

- Hidden terminals no longer keep repainting background agent output, which
  delayed typing echo and session switches in the selected terminal.
- Codex tabs launch in embedded mode when Pact passes configuration overrides,
  so they no longer print "Running without the shared background server" on
  every start.
- A terminal restored after an update restart is no longer marked unread just
  because its agent redrew the conversation. A completion the user actually
  waited for is still marked unread.

## [0.1.8] - 2026-09-17

### Fixed

- A web page that becomes the actively viewed tab now starts its faster polling
  immediately. A monitoring loop that was entering its wait at that exact moment
  could miss the wake-up and keep the rule's ordinary interval instead.
- `Restart current` on an agent session resumes the conversation again instead
  of silently starting a new one. When the conversation id is not known — after
  an unexpected exit, or while the session is still running — the agent opens
  its own conversation picker, so the previous conversation stays reachable
  rather than being lost.

### Changed

- A published release now shows the changelog entry for that version, together
  with what to download and how to verify it, in place of a generated list of
  commits.

## [0.1.6] - 2026-09-16

### Added

- Codex subscription limits are read from Codex itself when its session files
  age past ten minutes, so the panel keeps reporting without a recent Codex
  session. A failed live read keeps the last known figures and explains why.

### Fixed

- An agent that animates its screen is reported as busy instead of staying on
  "Input needed" for the whole turn after its question was answered, and
  terminal details name the verdict the indicator was derived from.

## [0.1.1] - 2026-09-07

### Added

- Current-user Windows Setup with prerequisite detection, in-place upgrades,
  Start menu integration, and uninstall support.
- Checksummed Setup alongside the portable ZIP and SPDX 2.2 SBOM.

### Changed

- Public installation and release-verification guidance is available in
  English and Russian and now treats Setup as the primary distribution.
- The supported desktop baseline is Windows 11 x64, with .NET 10 Runtime and
  WebView2 Runtime 150 or newer checked by Setup.

## [0.1.0] - 2026-09-04

### Added

- Initial public Windows x64 release of PACT:> Mission Control.
- Visible ConPTY-backed coding-agent and PowerShell terminal sessions.
- Project sessions, WebView2 pages, Docs & Notes, prompt actions, settings, Git
  helpers, and file-first author/reviewer scenarios.
- Documentation pane now has three tabs (Notes, Common MD's, Docs) and selects
  documents from a project tree in the right panel.
- A loopback, per-session agent control channel for requesting reviews,
  appending project notes, and opening browser tabs.
- A pinned, opt-in Hermes orchestrator for cross-session status and messaging,
  including optional workstation lock and unlock prompts.
- Scenario prompts are written only into a session that is idle with an empty
  composer and confirmed by the activity that follows, a detected question
  blocks a programmatic send from a scenario step or the orchestrator, and the
  folder-trust dialog is answered once before a review starts.
- Checksummed portable ZIP, SPDX 2.2 SBOM, and GitHub build attestations.

### Security

- Single-owner data-root lease and bounded cleanup of disposable runtime data.

[0.1.13]: https://github.com/s-titov-82/pact-mission-control/releases/tag/v0.1.13
[0.1.1]: https://github.com/s-titov-82/pact-mission-control/releases/tag/v0.1.1
[0.1.0]: https://github.com/s-titov-82/pact-mission-control/releases/tag/v0.1.0
