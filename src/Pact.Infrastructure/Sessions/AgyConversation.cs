using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Microsoft.Data.Sqlite;
using Pact.Infrastructure.Sessions.Agy;
using Message = Pact.Infrastructure.Sessions.ConversationHistory.Message;

namespace Pact.Infrastructure.Sessions;

// CLI 1.6 opens a version-1 trajectory by ID and manages its own summary index.
internal static class AgyConversation
{
	static AgyConversation()
	{
		if (OperatingSystem.IsLinux())
		{
			// Ubuntu ships only the versioned SONAME without the SQLite development package.
			var sqlite = NativeLibrary.Load("libsqlite3.so.0");
			NativeLibrary.SetDllImportResolver(Assembly.Load("SQLitePCLRaw.provider.sqlite3"),
				(name, _, _) => name == "sqlite3" ? sqlite : 0);
		}
	}

	private const int User = 14;
	private const int Assistant = 15;
	private const int Completed = 3;

	private static SqliteConnection Database(string path, SqliteOpenMode mode) =>
		new(new SqliteConnectionStringBuilder { DataSource = path, Mode = mode, Pooling = false, DefaultTimeout = 2 }.ToString());

	internal static List<Message> Read(string path, Guid id, CancellationToken token)
	{
		using var db = Database(path, SqliteOpenMode.ReadOnly);
		db.Open();
		using var command = db.CreateCommand();
		command.CommandText = "PRAGMA user_version";
		if (command.ExecuteScalar() is not 1L)
		{
			throw new InvalidDataException("Unsupported Antigravity conversation database version.");
		}
		// One SELECT holds a consistent snapshot including committed WAL pages.
		command.CommandText = """
			SELECT step_type, step_format, step_payload FROM steps
			WHERE step_type IN (14, 15) AND status = 3
			AND EXISTS (SELECT 1 FROM trajectory_meta WHERE cascade_id = $id)
			ORDER BY idx
			""";
		command.Parameters.AddWithValue("$id", id.ToString());
		using var rows = command.ExecuteReader();
		var parser = Step.Parser.WithDiscardUnknownFields(true);
		List<Message> messages = [];
		while (rows.Read())
		{
			token.ThrowIfCancellationRequested();
			if (rows.GetInt32(1) != 0)
			{
				throw new InvalidDataException("Unsupported Antigravity conversation step format.");
			}
			if (rows[2] is not byte[] payload)
			{
				throw new InvalidDataException("Missing Antigravity conversation step payload.");
			}
			var step = parser.ParseFrom(payload);
			if (step.Type != rows.GetInt32(0) || step.Status != Completed || step.Metadata?.CreatedAt is null)
			{
				throw new InvalidDataException("Invalid Antigravity conversation step.");
			}
			var time = step.Metadata.CreatedAt.ToDateTime().ToString("O", CultureInfo.InvariantCulture);
			if (step.Type == User && step.UserInput is { } input)
			{
				var text = input.UserResponse.Length > 0 ? input.UserResponse : string.Concat(input.Items.Select(item => item.Text));
				var images = input.Media.Select(media => ImageUrl(media.MimeType, media.InlineData))
					.Concat(input.Images.Select(image => ImageUrl(image.MimeType, DecodeImage(image.Base64Data)))).ToArray();
				if (text.Length != 0 || images.Length != 0)
				{
					messages.Add(new("user", text, time, images));
				}
			}
			else if (step.Type == Assistant && step.PlannerResponse is { } response)
			{
				var text = response.ModifiedResponse.Length > 0 ? response.ModifiedResponse : response.Response;
				if (text.Length > 0)
				{
					messages.Add(new("assistant", text, time, []));
				}
			}
			else
			{
				throw new InvalidDataException("Missing Antigravity dialogue content.");
			}
		}
		return messages.Exists(message => message.Role == "user") ? messages
			: throw new InvalidDataException("No completed user messages found for this Antigravity conversation.");
	}

	private static string ImageUrl(string mime, ByteString data) =>
		mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase) && mime.Length > 6 && !data.IsEmpty
			? $"data:{mime.ToLowerInvariant()};base64,{data.ToBase64()}"
			: throw new InvalidDataException("Cannot transfer an external or non-image Antigravity attachment.");

	private static ByteString DecodeImage(string encoded)
	{
		try
		{
			var bytes = ByteString.FromBase64(encoded);
			return bytes.IsEmpty ? throw new InvalidDataException("Empty embedded image.") : bytes;
		}
		catch (FormatException error)
		{
			throw new InvalidDataException("Invalid base64 in embedded image.", error);
		}
	}

	internal static void Write(string path, List<Message> messages, string directory, Guid id, CancellationToken token)
	{
		using var db = Database(path, SqliteOpenMode.ReadWrite);
		db.Open();
		using var transaction = db.BeginTransaction();
		using var command = db.CreateCommand();
		command.Transaction = transaction;
		var uri = new Uri(Path.TrimEndingDirectorySeparator(directory)).AbsoluteUri;
		var metadata = new TrajectoryMetadata
		{
			CreatedAt = Timestamp.FromDateTime(DateTime.UtcNow),
			RootConversationId = id.ToString(),
			InitializationStateId = Guid.NewGuid().ToString(),
			ProjectId = "default-cli-project",
			WorkspaceUris = { uri },
			Workspaces = { new Workspace { WorkspaceFolderAbsoluteUri = uri } }
		};
		var trajectory = Guid.NewGuid().ToString();
		command.CommandText = """
			PRAGMA user_version = 1;
			CREATE TABLE trajectory_meta (trajectory_id TEXT PRIMARY KEY, cascade_id TEXT, trajectory_type INTEGER, source INTEGER);
			CREATE TABLE trajectory_metadata_blob (id TEXT PRIMARY KEY DEFAULT 'main', data BLOB);
			CREATE TABLE steps (idx INTEGER PRIMARY KEY, step_type INTEGER NOT NULL DEFAULT 0, status INTEGER NOT NULL DEFAULT 0,
				has_subtrajectory NUMERIC NOT NULL DEFAULT false, metadata BLOB, error_details BLOB, permissions BLOB,
				task_details BLOB, render_info BLOB, step_payload BLOB, step_format INTEGER NOT NULL DEFAULT 0);
			CREATE INDEX idx_steps_status ON steps(status);
			CREATE INDEX idx_steps_step_type ON steps(step_type);
			CREATE TABLE gen_metadata (idx INTEGER PRIMARY KEY, data BLOB, size INTEGER NOT NULL DEFAULT 0);
			CREATE TABLE executor_metadata (idx INTEGER PRIMARY KEY, data BLOB);
			CREATE TABLE parent_references (idx INTEGER PRIMARY KEY, data BLOB);
			CREATE TABLE battle_mode_infos (idx INTEGER PRIMARY KEY, data BLOB);
			INSERT INTO trajectory_meta VALUES ($trajectory, $id, 4, 17);
			INSERT INTO trajectory_metadata_blob VALUES ('main', $data);
			""";
		command.Parameters.AddWithValue("$trajectory", trajectory);
		command.Parameters.AddWithValue("$id", id.ToString());
		command.Parameters.AddWithValue("$data", metadata.ToByteArray());
		command.ExecuteNonQuery();
		command.CommandText = """
			INSERT INTO steps (idx, step_type, status, metadata, step_payload) VALUES ($idx, $type, 3, $meta, $payload)
			""";
		var execution = Guid.NewGuid();
		for (var i = 0; i < messages.Count; i++)
		{
			token.ThrowIfCancellationRequested();
			var message = messages[i];
			var user = message.Role == "user";
			if (user)
			{
				execution = Guid.NewGuid();
			}
			var time = Timestamp.FromDateTimeOffset(DateTimeOffset.Parse(message.Timestamp, CultureInfo.InvariantCulture));
			var step = new Step
			{
				Type = user ? User : Assistant,
				Status = Completed,
				Metadata = new Metadata
				{
					CreatedAt = time,
					CompletedAt = time,
					Source = user ? 4 : 2,
					ExecutionId = execution.ToString(),
					SourceTrajectoryStepInfo = new Origin { TrajectoryId = trajectory, StepIndex = i, CascadeId = id.ToString() }
				}
			};
			if (user)
			{
				step.UserInput = new UserInput
				{
					UserResponse = message.Text,
					Items = { new Item { Text = message.Text } },
					ClientMessageId = Guid.NewGuid().ToString()
				};
				foreach (var image in message.Images)
				{
					var separator = image.IndexOf(";base64,", StringComparison.OrdinalIgnoreCase);
					if (separator <= 11 || !image.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
					{
						throw new InvalidDataException("Antigravity transfer requires embedded images.");
					}
					step.UserInput.Media.Add(new Media { MimeType = image[5..separator].ToLowerInvariant(), InlineData = DecodeImage(image[(separator + 8)..]) });
				}
			}
			else
			{
				if (message.Images.Length != 0)
				{
					throw new InvalidDataException("Cannot transfer assistant images to Antigravity.");
				}
				step.PlannerResponse = new PlannerResponse
				{
					Response = message.Text,
					ModifiedResponse = message.Text,
					MessageId = Guid.NewGuid().ToString(),
					StopReason = 2
				};
			}
			command.Parameters.Clear();
			command.Parameters.AddWithValue("$idx", i);
			command.Parameters.AddWithValue("$type", step.Type);
			command.Parameters.AddWithValue("$meta", step.Metadata.ToByteArray());
			command.Parameters.AddWithValue("$payload", step.ToByteArray());
			command.ExecuteNonQuery();
		}
		transaction.Commit();
	}
}
