using Google.Protobuf;
using Microsoft.Data.Sqlite;
using Pact.Infrastructure.Sessions.Agy;
using Pact.Core.Agents;
using Pact.Infrastructure.Sessions;

namespace Pact.Infrastructure.Tests.Sessions;

public sealed class ConversationTransferTests
{
	[TestCase(AgentKind.Codex)]
	[TestCase(AgentKind.Claude)]
	[Platform("Win")]
	public void Agy_round_trip_keeps_dialogue_images_and_original_and_rolls_back_an_unsaved_tab(AgentKind kind)
	{
		using var temp = TemporaryDirectory.Create();
		var token = TestContext.CurrentContext.CancellationToken;
		var profile = Profile(kind, temp.Path);
		var agy = Profile(AgentKind.Agy, temp.Path) with { NativeConfigDirectory = null };
		var source = Guid.NewGuid();
		var folder = kind == AgentKind.Codex ? "sessions" : Path.Combine("projects",
			new string(temp.Path.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray()));
		var path = Path.Combine(Directory.CreateDirectory(Path.Combine(temp.Path, folder)).FullName,
			kind == AgentKind.Codex ? $"rollout-test-{source}.jsonl" : $"{source}.jsonl");
		const string time = "2026-03-01T10:00:00Z";
		using (StreamWriter writer = new(path))
		{
			ConversationHistory.Write(writer, [new("user", "Что видно?", time, ["data:image/png;base64,QUJD"]),
				new("assistant", "Лес", time, []), new("user", "Ещё?", time, [])], kind, temp.Path, source, token);
		}
		var original = File.ReadAllText(path);
		string database;
		using (var first = ConversationTransfer.CopyLocal(profile, agy, temp.Path, null, source, temp.Path, token))
		{
			first.Id.ShouldNotBe(source);
			database = Path.Combine(temp.Path, "conversations", $"{first.Id}.db");
			using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString()))
			{
				db.Open();
				using var command = db.CreateCommand();
				command.CommandText = "PRAGMA user_version";
				command.ExecuteScalar().ShouldBe(1L);
				command.CommandText = "INSERT INTO steps(idx, step_type, status, step_payload) VALUES(3,132,3,x'ff'),(4,15,6,x'ff')";
				command.ExecuteNonQuery();
			}
			var presence = Directory.CreateDirectory(Path.Combine(temp.Path, "presence"));
			using var handle = File.Open(Path.Combine(presence.FullName, $"{first.Id}.lock"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite);
			using var second = ConversationTransfer.CopyLocal(agy, profile, temp.Path, Environment.ProcessId, Guid.NewGuid(), temp.Path, token);
			second.Id.ShouldNotBe(first.Id);
			var returned = Directory.GetFiles(temp.Path, $"*{second.Id}.jsonl", SearchOption.AllDirectories).Single();
			using var reader = File.OpenText(returned);
			var messages = ConversationHistory.Read(reader, kind, token);
			messages.Select(message => message.Text).ShouldBe(["Что видно?", "Лес", "Ещё?"]);
			messages.Select(message => message.Role).ShouldBe(["user", "assistant", "user"]);
			messages[0].Images.ShouldBe(["data:image/png;base64,QUJD"]);
			File.Exists(database).ShouldBeTrue();
			using (var saved = ConversationTransfer.CopyLocal(agy, profile, temp.Path, null, first.Id, temp.Path, token))
			{
				saved.Id.ShouldNotBe(second.Id);
			}
			using var other = File.Open(Path.Combine(presence.FullName, $"{Guid.NewGuid()}.lock"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite);
			Should.Throw<InvalidOperationException>(() => ConversationTransfer.CopyLocal(agy, profile, temp.Path,
				Environment.ProcessId, first.Id, temp.Path, token));
		}
		File.Exists(database).ShouldBeFalse();
		File.ReadAllText(path).ShouldBe(original);
	}

	[Test]
	public void Agy_transfer_requires_a_local_profile()
	{
		AgentProfileRecord agy = new("agy", AgentKind.Agy, "Agy", "agy", "agy --continue", "pwsh");
		ConversationTransfer.Supports(agy).ShouldBeTrue();
		ConversationTransfer.Supports(agy with { CommandTemplate = "agy --remote-agent" }).ShouldBeFalse();
		ConversationTransfer.Supports(agy with { CommandTemplate = "agy --project=work" }).ShouldBeFalse();
		ConversationTransfer.Supports(agy with { ResumeCommandTemplate = "agy -project work --continue" }).ShouldBeFalse();
		ConversationTransfer.Supports(agy with { ResumeCommandTemplate = "agy --new-project --conversation abc" }).ShouldBeFalse();
		ConversationTransfer.Supports(agy with { CommandTemplate = "agy -remote-agent" }).ShouldBeFalse();
		ConversationTransfer.Supports(agy with { NativeConfigDirectory = Path.GetTempPath() }).ShouldBeFalse();
	}

	[Test]
	public void Missing_presence_does_not_fall_back_to_the_saved_id()
	{
		using var temp = TemporaryDirectory.Create();
		var agy = Profile(AgentKind.Agy, temp.Path) with { NativeConfigDirectory = null };
		Should.Throw<InvalidOperationException>(() => ConversationTransfer.CopyLocal(agy, Profile(AgentKind.Codex, temp.Path),
			temp.Path, Environment.ProcessId, Guid.NewGuid(), temp.Path, default)).Message.ShouldContain("unique live conversation");
	}

	[TestCase("version")]
	[TestCase("format")]
	[TestCase("id")]
	[TestCase("payload")]
	public void Agy_rejects_unrecognized_or_incomplete_storage(string change)
	{
		using var temp = TemporaryDirectory.Create();
		var id = Guid.NewGuid();
		var path = WriteAgyFixture(temp.Path, id);
		using var db = OpenFixture(path);
		using var command = db.CreateCommand();
		switch (change)
		{
			case "version":
				command.CommandText = "PRAGMA user_version=9";
				command.ExecuteNonQuery();
				break;
			case "format":
				command.CommandText = "UPDATE steps SET step_format=1";
				command.ExecuteNonQuery().ShouldBe(3);
				break;
			case "id":
				command.CommandText = "UPDATE trajectory_meta SET cascade_id='other'";
				command.ExecuteNonQuery().ShouldBe(1);
				break;
			case "payload":
				command.CommandText = "UPDATE steps SET step_payload=NULL";
				command.ExecuteNonQuery().ShouldBe(3);
				break;
			default:
				throw new ArgumentOutOfRangeException(nameof(change));
		}
		Should.Throw<InvalidDataException>(() => AgyConversation.Read(path, id, default));
	}

	[TestCase("user", "data:image/png;base64,")]
	[TestCase("user", "data:image/png;base64,!!!")]
	[TestCase("user", "https://example.test/attachment.png")]
	[TestCase("assistant", "data:image/png;base64,QUJD")]
	public void Invalid_images_abort_before_publishing_the_agy_copy(string role, string url)
	{
		using var temp = TemporaryDirectory.Create();
		var id = Guid.NewGuid();
		var directory = Directory.CreateDirectory(Path.Combine(temp.Path, "sessions"));
		using (StreamWriter output = new(Path.Combine(directory.FullName, $"rollout-test-{id}.jsonl")))
		{
			ConversationHistory.Write(output, [new("user", "question", FixtureTime, [])], AgentKind.Codex, temp.Path, id, default);
			var type = role == "assistant" ? "agent_message" : "user_message";
			output.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
			{
				type = "event_msg",
				timestamp = FixtureTime,
				payload = new { type, message = "image", images = new[] { url } }
			}));
		}
		var agy = Profile(AgentKind.Agy, temp.Path) with { NativeConfigDirectory = null };
		Should.Throw<InvalidDataException>(() => ConversationTransfer.CopyLocal(Profile(AgentKind.Codex, temp.Path),
			agy, temp.Path, null, id, temp.Path, default));
		Directory.GetFiles(Path.Combine(temp.Path, "conversations")).ShouldBeEmpty();
	}

	[Test]
	public void Agy_reads_visible_text_and_skips_tool_only_responses()
	{
		using var temp = TemporaryDirectory.Create();
		var id = Guid.NewGuid();
		var path = WriteAgyFixture(temp.Path, id);
		using var db = OpenFixture(path);
		var user = ReadStep(db, 0);
		user.UserInput.UserResponse = "";
		user.UserInput.Media.Single().MimeType = "IMAGE/PNG";
		UpdateStep(db, 0, user);
		var reply = ReadStep(db, 1);
		reply.PlannerResponse.ModifiedResponse = "shown";
		UpdateStep(db, 1, reply);
		var tool = ReadStep(db, 2);
		// Unknown field 7 is a tool call. Neither its contents nor a blank turn should be copied.
		tool.PlannerResponse = PlannerResponse.Parser.ParseFrom([0x3a, 0x03, 0x0a, 0x01, 0x41]);
		UpdateStep(db, 2, tool);
		var messages = AgyConversation.Read(path, id, default);
		messages.Select(message => message.Text).ShouldBe(["question", "shown"]);
		messages[0].Images.ShouldBe(["data:image/png;base64,QUJD"]);
		user.UserInput.Media.Single().InlineData = ByteString.Empty;
		UpdateStep(db, 0, user);
		Should.Throw<InvalidDataException>(() => AgyConversation.Read(path, id, default));
		user.UserInput.Media.Clear();
		user.UserInput.Images.Add(new Image { MimeType = "application/pdf", Base64Data = "QUJD" });
		UpdateStep(db, 0, user);
		Should.Throw<InvalidDataException>(() => AgyConversation.Read(path, id, default));
	}

	private const string FixtureTime = "2026-03-01T10:00:00Z";

	private static string WriteAgyFixture(string folder, Guid id)
	{
		var path = Path.Combine(folder, $"{id}.db");
		File.Create(path).Dispose();
		AgyConversation.Write(path, [new("user", "question", FixtureTime, ["DATA:IMAGE/PNG;BASE64,QUJD"]),
			new("assistant", "original", FixtureTime, []), new("assistant", "tool", FixtureTime, [])], folder, id, default);
		return path;
	}

	private static SqliteConnection OpenFixture(string path)
	{
		var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
		db.Open();
		return db;
	}

	private static Step ReadStep(SqliteConnection db, int index)
	{
		using var command = db.CreateCommand();
		command.CommandText = "SELECT step_payload FROM steps WHERE idx=$index";
		command.Parameters.AddWithValue("$index", index);
		return Step.Parser.ParseFrom((byte[])command.ExecuteScalar()!);
	}

	private static void UpdateStep(SqliteConnection db, int index, Step step)
	{
		using var command = db.CreateCommand();
		command.CommandText = "UPDATE steps SET step_payload=$payload WHERE idx=$index";
		command.Parameters.AddWithValue("$payload", step.ToByteArray());
		command.Parameters.AddWithValue("$index", index);
		command.ExecuteNonQuery();
	}

	[Test]
	[Platform("Win,Linux")]
	public void Live_codex_distinguishes_the_user_thread_from_its_approval_reviewer()
	{
		var folder = Directory.CreateTempSubdirectory();
		try
		{
			var locks = folder.CreateSubdirectory("thread-writer-locks");
			var sessions = folder.CreateSubdirectory("sessions");
			var user = Guid.NewGuid();
			var reviewer = Guid.NewGuid();
			var sharing = OperatingSystem.IsLinux() ? FileShare.None : FileShare.ReadWrite;
			using var first = File.Open(Path.Combine(locks.FullName, $"{user}.lock"), FileMode.CreateNew, FileAccess.ReadWrite, sharing);
			using var second = File.Open(Path.Combine(locks.FullName, $"{reviewer}.lock"), FileMode.CreateNew, FileAccess.ReadWrite, sharing);
			File.WriteAllText(Path.Combine(sessions.FullName, $"rollout-test-{user}.jsonl"),
				"""{"type":"session_meta","payload":{"source":"cli","thread_source":"user"}}""");
			File.WriteAllText(Path.Combine(sessions.FullName, $"rollout-test-{reviewer}.jsonl"),
				"""{"type":"session_meta","payload":{"source":{"subagent":"review"},"thread_source":"guardian_review"}}""");

			LiveConversation.Find(AgentKind.Codex, folder.FullName, Environment.ProcessId).ShouldBe(user);
			if (OperatingSystem.IsLinux())
			{
				var alias = Directory.CreateSymbolicLink(Path.Combine(folder.FullName, "alias"), folder.FullName);
				LiveConversation.Find(AgentKind.Codex, alias.FullName, Environment.ProcessId).ShouldBe(user);
			}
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
