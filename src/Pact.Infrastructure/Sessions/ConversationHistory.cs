using System.Text.Json;
using Pact.Core.Agents;

namespace Pact.Infrastructure.Sessions;

// Import the actual dialogue, without replaying another account's instructions, tool invocations
// or permission decisions. Both CLIs also log internal requests containing duplicate messages.
internal static class ConversationHistory
{
	internal sealed record Message(string Role, string Text, string Timestamp, string[] Images);

	internal static List<Message> Read(StreamReader reader, AgentKind kind, CancellationToken token)
	{
		List<Message> messages = [];
		string[] pendingImages = [];
		Dictionary<string, (string? Parent, Message? Message)> branch = [];
		string? leaf = null;
		while (reader.ReadLine() is { } line)
		{
			token.ThrowIfCancellationRequested();
			if (string.IsNullOrWhiteSpace(line))
			{
				continue;
			}

			using var json = JsonDocument.Parse(line);
			var row = json.RootElement;
			if (kind == AgentKind.Codex)
			{
				ReadCodex(row, messages, ref pendingImages);
			}
			else if (Text(row, "uuid") is { } uuid && !IsTrue(row, "isSidechain"))
			{
				var message = ReadClaude(row);
				branch[uuid] = (Text(row, "parentUuid") ?? Text(row, "logicalParentUuid"), message);
				if (message is not null)
				{
					leaf = uuid;
				}
			}
		}

		if (kind == AgentKind.Claude)
		{
			while (leaf is not null && branch.Remove(leaf, out var entry))
			{
				if (entry.Message is not null)
				{
					messages.Add(entry.Message);
				}
				leaf = entry.Parent;
			}
			messages.Reverse();
		}

		if (!messages.Exists(message => message.Role == "user"))
		{
			throw new InvalidDataException("No user messages found in the conversation.");
		}
		return messages;
	}

	private static void ReadCodex(JsonElement row, List<Message> messages, ref string[] pendingImages)
	{
		var type = Text(row, "type");
		if (type is not ("event_msg" or "response_item"))
		{
			return;
		}

		var payload = row.GetProperty("payload");
		// Codex records the image bytes in the model input just before the visible user
		// event. Only that event carries the original text, without injected instructions.
		if (type == "response_item")
		{
			if (Text(payload, "type") == "message" && Text(payload, "role") == "user")
			{
				pendingImages = payload.GetProperty("content").EnumerateArray()
					.Where(part => Text(part, "type") == "input_image")
					.Select(part => Text(part, "image_url")).OfType<string>().ToArray();
			}
			return;
		}

		var timestamp = row.GetProperty("timestamp").GetString()!;
		switch (Text(payload, "type"))
		{
			case "thread_rolled_back":
				var turns = payload.GetProperty("num_turns").GetInt32();
				while (turns-- > 0 && messages.Count > 0)
				{
					var start = Math.Max(0, messages.FindLastIndex(message => message.Role == "user"));
					messages.RemoveRange(start, messages.Count - start);
				}
				break;
			case "user_message":
			case "agent_message":
				var role = Text(payload, "type") == "user_message" ? "user" : "assistant";
				var images = payload.TryGetProperty("images", out var data) && data.ValueKind == JsonValueKind.Array
					? data.EnumerateArray().Select(image => image.GetString()!).ToArray() : [];
				if (role == "user")
				{
					images = images.Length == 0 ? pendingImages : images;
					pendingImages = [];
				}
				messages.Add(new(role, Text(payload, "message") ?? "", timestamp, images));
				break;
			case "item_completed":
				var item = payload.GetProperty("item");
				if (Text(item, "type") is "UserMessage" or "AgentMessage")
				{
					var speaker = Text(item, "type") == "UserMessage" ? "user" : "assistant";
					var embedded = speaker == "user" ? pendingImages : [];
					if (speaker == "user")
					{
						pendingImages = [];
					}
					if (ReadContent(item, speaker, timestamp, embedded) is { } message)
					{
						messages.Add(message);
					}
				}
				break;
		}
	}

	private static Message? ReadClaude(JsonElement row)
	{
		var role = Text(row, "type");
		return role is "user" or "assistant" && !IsTrue(row, "isMeta") && !IsTrue(row, "isCompactSummary")
			&& row.TryGetProperty("message", out var body)
			? ReadContent(body, role, row.GetProperty("timestamp").GetString()!, [])
			: null;
	}

	private static Message? ReadContent(JsonElement body, string role, string timestamp, string[] embedded)
	{
		var content = body.GetProperty("content");
		if (content.ValueKind == JsonValueKind.String)
		{
			return new(role, content.GetString()!, timestamp, []);
		}

		List<string> text = [];
		List<string> images = [];
		foreach (var part in content.EnumerateArray())
		{
			switch (Text(part, "type"))
			{
				case "Text":
				case "text":
					text.Add(part.GetProperty("text").GetString()!);
					break;
				case "local_image":
					if (images.Count < embedded.Length)
					{
						images.Add(embedded[images.Count]);
					}
					else
					{
						text.Add($"[Image: {Text(part, "path")}]");
					}
					break;
				case "image" when part.TryGetProperty("source", out var source) && Text(source, "type") == "base64":
					images.Add($"data:{Text(source, "media_type")};base64,{Text(source, "data")}");
					break;
				case "image" when Text(part, "image_url") is { } url:
					images.Add(url);
					break;
			}
		}

		return text.Count == 0 && images.Count == 0 ? null : new(role, string.Join('\n', text), timestamp, [.. images]);
	}

	private static string? Text(JsonElement element, string property) =>
		element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

	private static bool IsTrue(JsonElement element, string property) =>
		element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.True;

	internal static void Write(StreamWriter writer, List<Message> messages, AgentKind kind, string cwd, Guid id, CancellationToken token)
	{
		if (kind == AgentKind.Codex)
		{
			var timestamp = DateTime.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
			writer.WriteLine(JsonSerializer.Serialize(new
			{
				timestamp,
				type = "session_meta",
				payload = new { id, timestamp, cwd, originator = "codex-tui", cli_version = "0.0.0", source = "cli", model_provider = "openai" }
			}));
		}

		Guid? parent = null;
		foreach (var message in messages)
		{
			token.ThrowIfCancellationRequested();
			if (kind == AgentKind.Codex)
			{
				WriteCodex(writer, message);
			}
			else
			{
				parent = WriteClaude(writer, message, cwd, id, parent);
			}
		}
	}

	private static void WriteCodex(StreamWriter writer, Message message)
	{
		var (role, text, timestamp, images) = message;
		var user = role == "user";
		List<object> content = [];
		foreach (var image in images)
		{
			content.Add(new { type = "input_image", image_url = image });
		}
		content.Add(new { type = user ? "input_text" : "output_text", text });
		writer.WriteLine(JsonSerializer.Serialize(new
		{
			timestamp,
			type = "response_item",
			payload = new { type = "message", role, content }
		}));
		object payload = user
			? new { type = "user_message", message = text, images }
			: new { type = "agent_message", message = text };
		writer.WriteLine(JsonSerializer.Serialize(new { timestamp, type = "event_msg", payload }));
	}

	private static Guid WriteClaude(StreamWriter writer, Message entry, string cwd, Guid sessionId, Guid? parentUuid)
	{
		var (role, text, timestamp, images) = entry;
		var uuid = Guid.NewGuid();
		List<object> content = [];
		foreach (var image in images)
		{
			var separator = image.IndexOf(";base64,", StringComparison.Ordinal);
			if (!image.StartsWith("data:image/", StringComparison.Ordinal) || separator < 0)
			{
				throw new InvalidDataException("This image cannot be embedded in Claude history.");
			}
			content.Add(new { type = "image", source = new { type = "base64", media_type = image[5..separator], data = image[(separator + 8)..] } });
		}
		if (text.Length > 0)
		{
			content.Add(new { type = "text", text });
		}
		object message = role == "user"
			? new { role, content }
			: new { role, type = "message", id = $"msg_{uuid:N}", content, stop_reason = "end_turn", usage = new { input_tokens = 0, output_tokens = 0 } };
		writer.WriteLine(JsonSerializer.Serialize(new { sessionId, cwd, uuid, parentUuid, type = role, timestamp, message }));
		return uuid;
	}
}
