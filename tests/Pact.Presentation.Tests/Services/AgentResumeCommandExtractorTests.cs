using Pact.Core.Agents;
using Pact.Presentation.Services;

namespace Pact.Presentation.Tests.Services;

public sealed class AgentResumeCommandExtractorTests
{
	[TestCase("/usr/local/bin/codex --model gpt-5.4 resume", "/usr/local/bin/codex --model gpt-5.4 resume")]
	[TestCase("codex --profile work resume 12345678", "codex --profile work resume")]
	[TestCase(null, "codex resume")]
	public void Live_codex_thread_preserves_profile(string? template, string expected)
	{
		var id = Guid.NewGuid();
		var command = AgentResumeCommandExtractor.BindCodexThread(template, id);
		command.ShouldBe($"{expected} {id:D}");
		AgentResumeCommandExtractor.IsConcreteResumeCommand(command).ShouldBeTrue();
	}

	[Test]
	public void Transfer_targets_only_generic_qualified_agy_commands()
	{
		AgentResumeCommandExtractor.IsGenericResumeCommand("agy -c", AgentKind.Agy).ShouldBeTrue();
		AgentResumeCommandExtractor.IsGenericResumeCommand("agy --resume", AgentKind.Agy).ShouldBeFalse();
		AgentResumeCommandExtractor.IsGenericResumeCommand("agy --conversation=123", AgentKind.Agy).ShouldBeFalse();
		AgentResumeCommandExtractor.IsGenericResumeCommand("codex -c", AgentKind.Codex).ShouldBeFalse();
		AgentResumeCommandExtractor.SetResumeCommandId("agy --mode plan --continue", "123", AgentKind.Agy)
			.ShouldBe("agy --mode plan --conversation 123");
	}

	[Test]
	public void Agy_reads_the_last_complete_exit_command_from_repainted_output()
	{
		const string command = "agy --conversation=f94ff02a-d8c8-458b-9360-9a8f5d886161";
		const string output = "agy --conversation=019f6050-35a4-7951-9748-47239487c08d\r\n"
			+ "Resume with -c (or command below):\r\n\u001b[32m" + command + "\u001b[0m\r\n"
			+ "PS C:\\Users\\example> ";

		AgentResumeCommandExtractor.TryExtract(output, AgentKind.Agy).ShouldBe(command);
		AgentResumeCommandExtractor.TryExtract(output).ShouldBe(command);
		AgentResumeCommandExtractor.TryGetResumeId(command).ShouldBe("f94ff02a-d8c8-458b-9360-9a8f5d886161");
		AgentResumeCommandExtractor.IsConcreteResumeCommand(command).ShouldBeTrue();
		AgentResumeCommandExtractor.TryExtract(output, AgentKind.Claude).ShouldBeNull();
	}

	[TestCase("agy --conversation=f94ff02a-d8c8-458b-9360-9a8f5d88")]
	[TestCase("agy --conversation=<id>")]
	[TestCase("agy --continue")]
	[TestCase("codex resume 019f6050-35a4-7951-9748-47239487c08d")]
	public void Agy_ignores_incomplete_or_unrelated_output(string output) =>
		AgentResumeCommandExtractor.TryExtract(output, AgentKind.Agy).ShouldBeNull();

	[TestCase("--continue")]
	[TestCase("-c")]
	[TestCase("--conversation=abc12345")]
	[TestCase("--resume abc12345")]
	public void Agy_preserves_wrapper_and_options_when_updating_or_clearing_the_id(string suffix)
	{
		const string prefix = "agy-personal --mode plan ";
		var updated = AgentResumeCommandExtractor.SetResumeCommandId(prefix + suffix, "abc12346", AgentKind.Agy);
		updated.ShouldBe(prefix + "--conversation abc12346");
		AgentResumeCommandExtractor.TryGetResumeId(updated).ShouldBe("abc12346");
		AgentResumeCommandExtractor.SetResumeCommandId(updated, null, AgentKind.Agy).ShouldBe(prefix + "--continue");
	}

	[Test]
	public void TryExtract_returns_latest_codex_resume_command_with_session_id()
	{
		var output = """
            Work complete.
            Earlier hint: codex resume older-session
            To continue this session, run codex resume 7f9f9a2e-1b3c-4c7a-9b0e-123456789abc
            """;

		var command = AgentResumeCommandExtractor.TryExtract(output);

		command.ShouldBe("codex resume 7f9f9a2e-1b3c-4c7a-9b0e-123456789abc");
	}

	[Test]
	public void TryExtract_returns_claude_resume_command_with_session_id()
	{
		var output = """
            Claude session ended.
            Resume with claude --resume 123e4567-e89b-12d3-a456-426614174000
            """;

		var command = AgentResumeCommandExtractor.TryExtract(output);

		command.ShouldBe("claude --resume 123e4567-e89b-12d3-a456-426614174000");
	}

	[Test]
	public void TryExtract_strips_terminal_escape_sequences()
	{
		var output = "\u001b[32mResume with codex resume session-42\u001b[0m";

		var command = AgentResumeCommandExtractor.TryExtract(output);

		command.ShouldBe("codex resume session-42");
	}

	[Test]
	public void TryExtract_strips_bare_control_chars_from_session_id()
	{
		// A repaint TUI can leave a bare control byte adjacent to the id; it must
		// not end up in the saved resume command (would break the next launch).
		var bell = (char)0x07;
		var backspace = (char)0x08;
		var output = $"To resume, run: codex resume session-42{bell}{backspace} done";

		var command = AgentResumeCommandExtractor.TryExtract(output);

		command.ShouldBe("codex resume session-42");
	}

	[Test]
	public void TryExtract_returns_codex_resume_command_from_codex_session_id()
	{
		var output = """
            Codex session ready.
            Session ID: 019f2a74-8e47-7a31-8d89-8f6c4d3d0a92
            """;

		var command = AgentResumeCommandExtractor.TryExtract(output, AgentKind.Codex);

		command.ShouldBe("codex resume 019f2a74-8e47-7a31-8d89-8f6c4d3d0a92");
	}

	[Test]
	public void TryExtract_ignores_session_id_without_codex_context()
	{
		var output = "Session ID: 019f2a74-8e47-7a31-8d89-8f6c4d3d0a92";

		var command = AgentResumeCommandExtractor.TryExtract(output);

		command.ShouldBeNull();
	}

	[Test]
	[TestCase("codex resume session-42")]
	[TestCase("codex.exe resume 019f2a74-8e47-7a31-8d89-8f6c4d3d0a92")]
	[TestCase("claude --resume 123e4567-e89b-12d3-a456-426614174000")]
	[TestCase("claude-personal --resume 123e4567-e89b-12d3-a456-426614174000")]
	[TestCase("codex-personal resume 019f2a74-8e47-7a31-8d89-8f6c4d3d0a92")]
	public void IsConcreteResumeCommand_accepts_commands_with_ids(string command) => AgentResumeCommandExtractor.IsConcreteResumeCommand(command).ShouldBeTrue();

	[Test]
	[TestCase(null)]
	[TestCase("")]
	[TestCase("codex resume")]
	[TestCase("codex resume --last")]
	[TestCase("codex resume <id>")]
	[TestCase("codex resume fallback")]
	[TestCase("claude --resume")]
	[TestCase("claude-personal --resume")]
	public void IsConcreteResumeCommand_rejects_generic_or_placeholder_commands(string? command) => AgentResumeCommandExtractor.IsConcreteResumeCommand(command).ShouldBeFalse();

	[Test]
	public void SetResumeCommandId_appends_id_to_saved_resume_command()
	{
		var updated = AgentResumeCommandExtractor.SetResumeCommandId(
			"claude-personal --resume",
			"123e4567-e89b-12d3-a456-426614174000");

		updated.ShouldBe("claude-personal --resume 123e4567-e89b-12d3-a456-426614174000");
	}

	[Test]
	public void SetResumeCommandId_replaces_only_trailing_id()
	{
		var updated = AgentResumeCommandExtractor.SetResumeCommandId(
			"claude-personal --resume old-session-id-41",
			"new-session-id-42");

		updated.ShouldBe("claude-personal --resume new-session-id-42");
	}

	[Test]
	public void SetResumeCommandId_clears_only_trailing_id()
	{
		var updated = AgentResumeCommandExtractor.SetResumeCommandId(
			"codex-personal resume 019f2a74-8e47-7a31-8d89-8f6c4d3d0a92",
			resumeId: null);

		updated.ShouldBe("codex-personal resume");
	}

	[Test]
	public void SetResumeCommandId_preserves_command_when_it_has_no_resume_marker()
	{
		var updated = AgentResumeCommandExtractor.SetResumeCommandId(
			"wsl claude-personal",
			"123e4567-e89b-12d3-a456-426614174000");

		updated.ShouldBe("wsl claude-personal");
	}

	[Test]
	public void TryGetResumeId_returns_trailing_resume_id()
	{
		var id = AgentResumeCommandExtractor.TryGetResumeId(
			"claude --resume 123e4567-e89b-12d3-a456-426614174000");

		id.ShouldBe("123e4567-e89b-12d3-a456-426614174000");
	}

	[Test]
	[TestCase(null)]
	[TestCase("")]
	[TestCase("claude --resume")]
	[TestCase("codex resume fallback")]
	public void TryGetResumeId_rejects_missing_or_non_concrete_ids(string? resumeCommand) => AgentResumeCommandExtractor.TryGetResumeId(resumeCommand).ShouldBeNull();

	[Test]
	[TestCase("Usage: codex resume <id>")]
	[TestCase("Run codex resume <SESSION_ID> to continue")]
	[TestCase("claude --resume <id>")]
	[TestCase("codex resume [session]")]
	[TestCase("codex resume fallback")]
	public void TryExtract_ignores_placeholder_usage_text(string output)
	{
		var command = AgentResumeCommandExtractor.TryExtract(output);

		command.ShouldBeNull();
	}

	[Test]
	[TestCase("codex resume")]
	[TestCase("codex resume --last")]
	[TestCase("claude --resume")]
	[TestCase("claude --continue")]
	public void TryExtract_ignores_generic_resume_commands(string output)
	{
		var command = AgentResumeCommandExtractor.TryExtract(output);

		command.ShouldBeNull();
	}
}
