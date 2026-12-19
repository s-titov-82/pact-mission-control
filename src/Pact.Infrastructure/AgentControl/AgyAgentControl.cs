using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Pact.Infrastructure.AgentControl;

/// <summary>Owns the additional workspace used by one Antigravity terminal to discover Pact.</summary>
public static class AgyAgentControl
{
	private const string ConfigName = "mcp_config.json";
	private const string GuidanceName = "AGENTS.md";
	private const string McpSkillName = "PactMcpSkill.md";
	private const string CommonSkillName = "PactCommonSkill.md";
	private const string SettingsName = "pact-settings.json";

	internal static string Write(string stagingRoot, string sessionId, Uri endpoint, string token, PactSkillPublication? publication)
	{
		var workspace = Workspace(stagingRoot, sessionId);
		var agents = Path.Combine(workspace, ".agents");
		EnsureDirectory(workspace);
		EnsureDirectory(agents);

		// Agy sends environment placeholders literally in HTTP headers. Never include the
		// expanded header in the command line, the shared configuration or the guidance.
		var json = new JsonObject
		{
			["mcpServers"] = new JsonObject
			{
				["pact"] = new JsonObject
				{
					["serverUrl"] = endpoint.AbsoluteUri,
					["headers"] = new JsonObject { ["Authorization"] = $"Bearer {token}" }
				}
			}
		};
		AgentControlLaunchInjection.WriteConfiguration(agents, ConfigName, json.ToJsonString(), overwrite: true);
		if (!string.IsNullOrWhiteSpace(publication?.CommonSkillPath) && !string.IsNullOrWhiteSpace(publication.McpSkillPath))
		{
			// Agy can read its added workspace without a separate outside-workspace grant.
			var mcp = AgentControlLaunchInjection.WriteConfiguration(workspace, McpSkillName,
				File.ReadAllText(publication.McpSkillPath), overwrite: true);
			var common = AgentControlLaunchInjection.WriteConfiguration(workspace, CommonSkillName,
				File.ReadAllText(publication.CommonSkillPath), overwrite: true);
			var guidance = PactInstructionText.Build(true, mcp, common);
			var schemas = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
				".gemini", "antigravity-cli", "mcp", "pact");
			guidance += " Antigravity can defer Pact tools. If a requested tool is missing from the initial list,"
				+ $" use the built-in file reader directly on `{Path.Combine(schemas, "<tool_name>.json")}`"
				+ " (replace <tool_name> with e.g. pact_request_review or pact_get_review_turn),"
				+ " then use Antigravity's built-in MCP invocation tool. Do not list directories or run shell commands"
				+ " to discover Pact tools. A schema alone does not confirm that a call succeeded.";
			AgentControlLaunchInjection.WriteConfiguration(workspace, GuidanceName, guidance, overwrite: true);
		}
		return workspace;
	}

	internal static LaunchInjection AddSkills(string stagingRoot, string sessionId, LaunchInjection injection,
		IReadOnlyList<(string Manifest, string Name, bool Enabled)> changes, IEnumerable<string> nativeNames)
	{
		var workspace = Workspace(stagingRoot, sessionId);
		var agents = Path.Combine(workspace, ".agents");
		EnsureDirectory(workspace);
		EnsureDirectory(agents);
		var entries = new JsonArray();
		HashSet<string> include = new(nativeNames, StringComparer.OrdinalIgnoreCase);
		HashSet<string> directories = new(StringComparer.OrdinalIgnoreCase);
		HashSet<string> exclude = new(StringComparer.OrdinalIgnoreCase);
		foreach (var (manifest, name, enabled) in changes)
		{
			var directory = Path.GetDirectoryName(manifest);
			var names = enabled ? include : exclude;
			names.Add(Path.GetFileName(directory)!);
			names.Add(name);
			if (enabled && directories.Add(directory!))
			{
				entries.Add(new JsonObject { ["path"] = directory });
			}
		}
		// Exclusions apply across every root. Never hide an explicitly enabled namesake.
		exclude.ExceptWith(include);
		var settings = new JsonObject
		{
			["entries"] = entries,
			["exclude"] = new JsonArray(exclude.Select(value => (JsonNode?)value).ToArray())
		};
		AgentControlLaunchInjection.WriteConfiguration(agents, "skills.json", settings.ToJsonString(), overwrite: true);
		return injection.Arguments.Contains(workspace) ? injection : injection with { Arguments = [.. injection.Arguments, "--add-dir", workspace] };
	}

	/// <summary>Extends Agy's saved allow list for this launch without exposing user rules in the process command line.</summary>
	public static LaunchInjection PreserveAllowedTools(string stagingRoot, string sessionId, LaunchInjection injection,
		Action<string> reportDiagnostic)
	{
		ArgumentNullException.ThrowIfNull(injection);
		ArgumentNullException.ThrowIfNull(reportDiagnostic);
		ArgumentException.ThrowIfNullOrWhiteSpace(stagingRoot);
		ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
		return PreserveAllowedTools(stagingRoot, sessionId, injection, reportDiagnostic, UserSettingsPath);
	}

	internal static string UserSettingsPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
		".gemini", "antigravity-cli", "settings.json");

	internal static LaunchInjection PreserveAllowedTools(string stagingRoot, string sessionId, LaunchInjection injection,
		Action<string> reportDiagnostic, string userSettingsPath)
	{
		var args = injection.Arguments.ToList();
		var index = args.IndexOf("--settings");
		if (index < 0)
		{
			return injection;
		}
		if (index + 1 == args.Count)
		{
			reportDiagnostic("Antigravity --settings has no value. Pact tools may need manual approval.");
			args.RemoveAt(index);
			return injection with { Arguments = args };
		}
		try
		{
			var content = File.ReadAllText(userSettingsPath);
			if (string.IsNullOrWhiteSpace(content))
			{
				return injection;
			}
			var saved = JsonNode.Parse(content)?["permissions"]?["allow"]?.AsArray();
			if (saved is not { Count: > 0 })
			{
				return injection;
			}
			var workspace = Workspace(stagingRoot, sessionId);
			EnsureDirectory(workspace);
			var settings = ReadSessionSettings(workspace, args[index + 1]);
			if (settings["permissions"]?["allow"] is not JsonArray grants)
			{
				return injection;
			}
			// Agy replaces each supplied array wholesale, including on --conversation.
			var merged = saved.DeepClone().AsArray();
			foreach (var grant in grants)
			{
				if (!merged.Any(rule => JsonNode.DeepEquals(rule, grant)))
				{
					merged.Add(grant?.DeepClone());
				}
			}
			settings["permissions"]!["allow"] = merged;
			args[index + 1] = AgentControlLaunchInjection.WriteConfiguration(workspace, SettingsName, settings.ToJsonString(), overwrite: true);
		}
		catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
		{
			return injection;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
		{
			// Leave Agy in control of its permissions if the saved rules cannot be read.
			reportDiagnostic("Could not merge Antigravity permissions. Pact tools may need manual approval.");
			args.RemoveRange(index, 2);
		}
		return injection with { Arguments = args };
	}

	private static JsonObject ReadSessionSettings(string workspace, string argument) =>
		JsonNode.Parse(argument == Path.Combine(workspace, SettingsName) ? File.ReadAllText(argument) : argument) as JsonObject
			?? throw new JsonException("Expected an Antigravity settings object.");

	internal static LaunchInjection MergeDenials(string stagingRoot, string sessionId, LaunchInjection injection,
		List<string> denied, string settingsPath, Action<string>? reportDiagnostic)
	{
		try
		{
			var content = File.Exists(settingsPath) ? File.ReadAllText(settingsPath) : null;
			var previous = string.IsNullOrWhiteSpace(content) ? null : JsonNode.Parse(content)?["permissions"]?["deny"];
			var rules = previous?.AsArray() ?? new JsonArray();
			if (rules.Any(item => item is not JsonValue value || !value.TryGetValue<string>(out _)))
			{
				throw new JsonException("Expected a list of permission rules.");
			}
			foreach (var rule in denied)
			{
				if (!rules.Any(item => item?.GetValue<string>() == rule))
				{
					rules.Add(rule);
				}
			}
			return AddDenials(stagingRoot, sessionId, injection, rules);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
		{
			reportDiagnostic?.Invoke($"Antigravity MCP tool restrictions were not applied. Check permissions.deny in {settingsPath} and session staging.");
			return injection;
		}
	}

	internal static LaunchInjection AddDenials(string stagingRoot, string sessionId, LaunchInjection injection, JsonArray rules)
	{
		var args = injection.Arguments.ToList();
		var index = args.IndexOf("--settings");
		if (index >= 0 && index + 1 == args.Count)
		{
			throw new InvalidOperationException("Antigravity --settings has no value.");
		}
		var workspace = Workspace(stagingRoot, sessionId);
		EnsureDirectory(workspace);
		var settings = index < 0 ? new JsonObject() : ReadSessionSettings(workspace, args[index + 1]);
		settings["permissions"] ??= new JsonObject();
		settings["permissions"]!["deny"] = rules.DeepClone();
		var path = AgentControlLaunchInjection.WriteConfiguration(workspace, SettingsName, settings.ToJsonString(), overwrite: true);
		if (index < 0)
		{
			args.AddRange(["--settings", path]);
		}
		else
		{
			args[index + 1] = path;
		}
		return injection with { Arguments = args };
	}

	internal static LaunchInjection AddServers(string stagingRoot, string sessionId, LaunchInjection injection,
		IReadOnlyList<McpCatalogServer> servers, JsonObject overrides)
	{
		if (servers.Count == 0 && overrides.Count == 0)
		{
			return injection;
		}
		var workspace = Workspace(stagingRoot, sessionId);
		var agents = Path.Combine(workspace, ".agents");
		var attached = injection.Arguments.Contains(workspace);
		EnsureDirectory(workspace);
		EnsureDirectory(agents);
		var configuration = Path.Combine(agents, ConfigName);
		var json = attached && File.Exists(configuration) ? JsonNode.Parse(File.ReadAllText(configuration))!.AsObject()
			: new JsonObject { ["mcpServers"] = new JsonObject() };
		var definitions = json["mcpServers"]!.AsObject();
		foreach (var (name, definition) in overrides)
		{
			definitions.Add(name, definition?.DeepClone());
		}
		foreach (var server in servers)
		{
			var definition = new JsonObject();
			if (server.Url is not null)
			{
				definition["serverUrl"] = server.Url;
				if (server.BearerTokenVariable is { } variable)
				{
					definition["headers"] = new JsonObject { ["Authorization"] = "Bearer " + Resolve(variable) };
				}
			}
			else
			{
				definition["command"] = server.Command;
				definition["args"] = new JsonArray(server.Arguments.Select(value => (JsonNode?)value).ToArray());
				var env = new JsonObject();
				foreach (var name in server.EnvironmentVariables)
				{
					env[name] = Resolve(name);
				}
				definition["env"] = env;
			}
			definitions.Add(server.AgentName, definition);
		}
		AgentControlLaunchInjection.WriteConfiguration(agents, ConfigName, json.ToJsonString(), overwrite: true);
		return attached ? injection : injection with { Arguments = [.. injection.Arguments, "--add-dir", workspace] };

		string Resolve(string name)
		{
			return injection.EnvironmentVariables.GetValueOrDefault(name)
				?? Environment.GetEnvironmentVariable(name)
				?? throw new InvalidOperationException($"Missing environment variable {name} for Antigravity MCP.");
		}
	}

	/// <summary>Prevents an incomplete cleanup from reattaching stale credentials or skill rules.</summary>
	public static void EnsureClean(string stagingRoot, string sessionId)
	{
		var workspace = Workspace(stagingRoot, sessionId);
		var agents = Path.Combine(workspace, ".agents");
		if (IsLink(workspace) || IsLink(agents) || File.Exists(Path.Combine(workspace, SettingsName)) || File.Exists(Path.Combine(agents, ConfigName))
			|| File.Exists(Path.Combine(agents, "skills.json")) || File.Exists(Path.Combine(workspace, GuidanceName))
			|| File.Exists(Path.Combine(workspace, McpSkillName)) || File.Exists(Path.Combine(workspace, CommonSkillName)))
		{
			throw new IOException("The previous Antigravity session workspace could not be cleared.");
		}
	}

	/// <summary>Removes only Pact's own files after revocation. Startup retries locked session staging.</summary>
	public static void Remove(string stagingRoot, string sessionId)
	{
		var workspace = Workspace(stagingRoot, sessionId);
		var agents = Path.Combine(workspace, ".agents");
		try
		{
			if (!Directory.Exists(workspace) || IsLink(workspace) || IsLink(agents))
			{
				return;
			}
			if (Directory.Exists(agents))
			{
				File.Delete(Path.Combine(agents, ConfigName));
				File.Delete(Path.Combine(agents, "skills.json"));
			}
			File.Delete(Path.Combine(workspace, GuidanceName));
			File.Delete(Path.Combine(workspace, McpSkillName));
			File.Delete(Path.Combine(workspace, CommonSkillName));
			File.Delete(Path.Combine(workspace, SettingsName));
			if (Directory.Exists(agents))
			{
				Directory.Delete(agents);
			}
			Directory.Delete(workspace);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
		{
			// A revoked credential cannot authenticate. Never block terminal shutdown on cleanup.
		}
	}

	private static string Workspace(string stagingRoot, string sessionId)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(stagingRoot);
		ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
		// Saved session IDs are user-editable. Keep every possible ID in a single safe path segment.
		var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sessionId)));
		return Path.Combine(stagingRoot, $"agy-{key}");
	}

	private static bool IsLink(string path) => new DirectoryInfo(path).LinkTarget is not null;

	private static void EnsureDirectory(string path)
	{
		if (IsLink(path))
		{
			throw new IOException("An Antigravity session directory cannot be a link.");
		}
		Directory.CreateDirectory(path);
	}
}
