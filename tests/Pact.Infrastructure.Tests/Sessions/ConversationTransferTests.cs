using Pact.Core.Agents;
using Pact.Infrastructure.Sessions;

namespace Pact.Infrastructure.Tests.Sessions;

public sealed class ConversationTransferTests
{
	[Test]
	[Platform("Win")]
	public void Live_codex_distinguishes_the_user_thread_from_its_approval_reviewer()
	{
		var folder = Directory.CreateTempSubdirectory();
		try
		{
			var locks = folder.CreateSubdirectory("thread-writer-locks");
			var sessions = folder.CreateSubdirectory("sessions");
			var user = Guid.NewGuid();
			var reviewer = Guid.NewGuid();
			using var first = File.Open(Path.Combine(locks.FullName, $"{user}.lock"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite);
			using var second = File.Open(Path.Combine(locks.FullName, $"{reviewer}.lock"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite);
			File.WriteAllText(Path.Combine(sessions.FullName, $"rollout-test-{user}.jsonl"),
				"""{"type":"session_meta","payload":{"source":"cli","thread_source":"user"}}""");
			File.WriteAllText(Path.Combine(sessions.FullName, $"rollout-test-{reviewer}.jsonl"),
				"""{"type":"session_meta","payload":{"source":{"subagent":"review"},"thread_source":"guardian_review"}}""");

			LiveConversation.Find(AgentKind.Codex, folder.FullName, Environment.ProcessId).ShouldBe(user);
		}
		finally
		{
			folder.Delete(recursive: true);
		}
	}

	[Test]
	public void Round_trip_keeps_visible_turns_and_embedded_images_without_replaying_internal_requests()
	{
		var folder = Directory.CreateTempSubdirectory();
		try
		{
			var token = TestContext.CurrentContext.CancellationToken;
			var codex = Profile(AgentKind.Codex, folder.FullName);
			var claude = Profile(AgentKind.Claude, folder.FullName);
			var original = Guid.CreateVersion7();
			var sessions = folder.CreateSubdirectory("sessions");
			var path = Path.Combine(sessions.FullName, $"rollout-example-{original}.jsonl");
			const string history = """
				{"type":"response_item","payload":{"type":"message","role":"user","content":[{"type":"input_text","text":"internal"},{"type":"input_image","image_url":"data:image/png;base64,QUJD"}]}}
				{"type":"event_msg","timestamp":"2026-03-01T10:00:00Z","payload":{"type":"item_completed","item":{"type":"UserMessage","content":[{"type":"local_image","path":"gone.png"},{"type":"text","text":"Что на картинке?"}]}}}
				{"type":"event_msg","timestamp":"2026-03-01T10:00:01Z","payload":{"type":"item_completed","item":{"type":"AgentMessage","content":[{"type":"Text","text":"Лес"}]}}}
				{"type":"event_msg","timestamp":"2026-03-01T10:00:02Z","payload":{"type":"user_message","message":"discarded"}}
				{"type":"event_msg","timestamp":"2026-03-01T10:00:03Z","payload":{"type":"thread_rolled_back","num_turns":1}}
				""";
			File.WriteAllText(path, history);
			using var first = ConversationTransfer.Copy(codex, claude, folder.FullName, null, original, token);
			first.Accept();
			var copy = folder.GetFiles($"{first.Id}.jsonl", SearchOption.AllDirectories).Single();
			using (var second = ConversationTransfer.Copy(claude, codex, folder.FullName, null, first.Id, token))
			{
				var returned = sessions.GetFiles($"*-{second.Id}.jsonl", SearchOption.AllDirectories).Single();
				using var reader = returned.OpenText();
				var messages = ConversationHistory.Read(reader, AgentKind.Codex, token);
				messages.Select(message => message.Text).ShouldBe(["Что на картинке?", "Лес"]);
				messages[0].Images.ShouldBe(["data:image/png;base64,QUJD"]);
			}

			sessions.GetFiles("*", SearchOption.AllDirectories).ShouldHaveSingleItem().FullName.ShouldBe(path);
			File.ReadAllText(path).ShouldBe(history);
			File.Exists(copy.FullName).ShouldBeTrue();
		}
		finally
		{
			folder.Delete(recursive: true);
		}
	}

	[Test]
	public void Claude_follows_the_current_branch_through_tool_results_and_compaction()
	{
		const string history = """
			{"uuid":"a","type":"user","timestamp":"2026-01-01T00:00:00Z","message":{"content":"question"}}
			{"uuid":"b","parentUuid":"a","type":"assistant","timestamp":"2026-01-01T00:01:00Z","message":{"content":"abandoned"}}
			{"uuid":"c","parentUuid":"a","type":"user","timestamp":"2026-01-01T00:02:00Z","message":{"content":[{"type":"tool_result","content":"internal"}]}}
			{"uuid":"d","logicalParentUuid":"c","type":"system","subtype":"compact_boundary"}
			{"uuid":"e","parentUuid":"d","type":"assistant","timestamp":"2026-01-01T00:03:00Z","message":{"content":[{"type":"text","text":"answer"}]}}
			""";
		using MemoryStream stream = new(System.Text.Encoding.UTF8.GetBytes(history));
		using StreamReader reader = new(stream);
		var messages = ConversationHistory.Read(reader, AgentKind.Claude, TestContext.CurrentContext.CancellationToken);
		messages.Select(message => message.Text).ShouldBe(["question", "answer"]);
	}

	private static AgentProfileRecord Profile(AgentKind kind, string folder) =>
		new(kind.ToString(), kind, kind.ToString(), kind.ToString().ToLowerInvariant(), null, "pwsh")
		{
			NativeConfigDirectory = folder
		};
}
