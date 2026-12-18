using System.Text.Json.Nodes;
using Pact.Core.AgentControl;
using Pact.Core.Agents;
using Pact.Infrastructure.AgentControl;

namespace Pact.Infrastructure.Tests.AgentControl;

public sealed class AgentControlLaunchInjectionTests
{
	private static readonly IReadOnlyList<string> ClaudeTemplate =
		["--mcp-config", "{configPath}"];
	private static readonly IReadOnlyList<string> CodexTemplate =
	[
		"-c",
		"mcp_servers.pact.url={endpointUrl}",
		"-c",
		"mcp_servers.pact.bearer_token_env_var={tokenEnvVar}"
	];
	private string _configurationDirectory = string.Empty;

	[SetUp]
	public void SetUp()
	{
		_configurationDirectory = Path.Combine(Path.GetTempPath(), "pact-agent-control", Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(_configurationDirectory);
	}

	[TearDown]
	public void TearDown()
	{
		if (Directory.Exists(_configurationDirectory))
		{
			Directory.Delete(_configurationDirectory, recursive: true);
		}
	}

	[Test]
	public void Agy_rejects_empty_workspace_keys_and_handles_a_missing_settings_value()
	{
		Should.Throw<ArgumentException>(() => AgyAgentControl.Remove(_configurationDirectory, " "));
		Should.Throw<ArgumentException>(() => AgyAgentControl.EnsureClean("", "tab"));
		List<string> warnings = [];
		LaunchInjection launch = new(["--settings"], new Dictionary<string, string>());
		AgyAgentControl.PreserveAllowedTools(_configurationDirectory, "tab", launch, warnings.Add).Arguments.ShouldBeEmpty();
		warnings.Count.ShouldBe(1);
		Should.Throw<InvalidOperationException>(() => AgyAgentControl.AddDenials(_configurationDirectory, "tab", launch, ["mcp(block/*)"]));
	}

	[Test]
	public void Agy_keeps_saved_tool_grants_when_resuming_and_combining_mcp_denials()
	{
		var path = Path.Combine(_configurationDirectory, "settings.json");
		var template = AgentControlArgumentTemplates.For(AgentKind.Agy, "agy --conversation abc");
		foreach (var name in new[] { "native", "newly-saved" })
		{
			var original = $$"""{"permissions":{"allow":["mcp({{name}}/*)","mcp(pact/pact_request_review)"],"ask":["command(confirm)"]},"other":"private"}""";
			File.WriteAllText(path, original);
			var launch = AgentControlLaunchInjection.Create(template, [], _configurationDirectory, "tab", new Uri("http://127.0.0.1/mcp/"), "token");
			launch = AgyAgentControl.PreserveAllowedTools(_configurationDirectory, "tab", launch, Assert.Fail, path);
			launch = AgyAgentControl.AddDenials(_configurationDirectory, "tab", launch, ["mcp(blocked/*)"]);
			var settings = File.ReadAllText(launch.Arguments[3]);
			var permissions = JsonNode.Parse(settings)!["permissions"]!;
			permissions["allow"]!.AsArray().Select(rule => rule!.GetValue<string>()).ShouldBe(
				[$"mcp({name}/*)", "mcp(pact/pact_request_review)", "mcp(pact/pact_get_review_turn)", "mcp(pact/pact_submit_review_turn)"]);
			permissions["deny"]![0]!.GetValue<string>().ShouldBe("mcp(blocked/*)");
			permissions["ask"].ShouldBeNull();
			settings.ShouldNotContain("private");
			File.ReadAllText(path).ShouldBe(original);
			AgyAgentControl.Remove(_configurationDirectory, "tab");
			File.Exists(launch.Arguments[3]).ShouldBeFalse();
		}
	}

	[Test]
	public void Agy_leaves_user_settings_in_control_when_the_allow_list_cannot_be_read()
	{
		var path = Path.Combine(_configurationDirectory, "settings.json");
		File.WriteAllText(path, """{"permissions":{"allow":"invalid"}}""");
		var template = AgentControlArgumentTemplates.For(AgentKind.Agy);
		var launch = AgentControlLaunchInjection.Create(template, [], _configurationDirectory, "tab", new Uri("http://127.0.0.1/mcp/"), "token");
		List<string> warnings = [];
		var result = AgyAgentControl.PreserveAllowedTools(_configurationDirectory, "tab", launch, warnings.Add, path);
		result.Arguments.ShouldBe(["--add-dir", launch.Arguments[1]]);
		warnings.Count.ShouldBe(1);
	}

	[Test]
	public void Agy_isolates_credentials_and_grants_only_the_review_protocol()
	{
		var template = AgentControlArgumentTemplates.For(AgentKind.Agy);
		var endpoint = new Uri("http://127.0.0.1:5000/mcp/");
		var first = AgentControlLaunchInjection.Create(template, [], _configurationDirectory, "../outside", endpoint, "token-1");
		var second = AgentControlLaunchInjection.Create(template, [], _configurationDirectory, "other", endpoint, "token-2");

		first.Arguments[0].ShouldBe("--add-dir");
		var workspace = first.Arguments[1];
		Path.GetDirectoryName(Path.GetFullPath(workspace)).ShouldBe(_configurationDirectory);
		workspace.ShouldNotBe(second.Arguments[1]);
		first.Arguments[2].ShouldBe("--settings");
		var allow = JsonNode.Parse(first.Arguments[3])!["permissions"]!["allow"]!.AsArray();
		allow.Select(node => node!.GetValue<string>()).ShouldBe(
			["mcp(pact/pact_request_review)", "mcp(pact/pact_get_review_turn)", "mcp(pact/pact_submit_review_turn)"]);
		string.Join(' ', first.Arguments).ShouldNotContain("token-1");
		first.EnvironmentVariables.Values.ShouldNotContain("token-1");
		var file = Path.Combine(workspace, ".agents", "mcp_config.json");
		var server = JsonNode.Parse(File.ReadAllText(file))!["mcpServers"]!["pact"]!;
		server["serverUrl"]!.GetValue<string>().ShouldBe(endpoint.AbsoluteUri);
		server["headers"]!["Authorization"]!.GetValue<string>().ShouldBe("Bearer token-1");

		AgyAgentControl.Remove(_configurationDirectory, "../outside");
		Directory.Exists(workspace).ShouldBeFalse();
		File.ReadAllText(Path.Combine(second.Arguments[1], ".agents", "mcp_config.json")).ShouldContain("Bearer token-2");
	}

	[Test]
	public void Create_WritesARemoteConfigFileWhenTheTemplateAsksForOne()
	{
		var injection = AgentControlLaunchInjection.Create(
			ClaudeTemplate,
			[],
			_configurationDirectory,
			"session-1",
			new Uri("http://127.0.0.1:5000/mcp/"),
			"token-1");

		injection.Arguments[0].ShouldBe("--mcp-config");
		var path = injection.Arguments[1];
		File.Exists(path).ShouldBeTrue();
		var server = JsonNode.Parse(File.ReadAllText(path))!["mcpServers"]!["pact"]!;
		server["type"]!.GetValue<string>().ShouldBe(
			"http",
			"an agent that cannot tell a remote server from a local one rejects the configuration");
		server["url"]!.GetValue<string>().ShouldBe("http://127.0.0.1:5000/mcp/");
	}

	[Test]
	public void Create_KeepsTheCredentialOutOfTheConfigFile()
	{
		var injection = AgentControlLaunchInjection.Create(
			ClaudeTemplate,
			[],
			_configurationDirectory,
			"session-1",
			new Uri("http://127.0.0.1:5000/mcp/"),
			"token-1");

		var path = injection.Arguments[1];
		var contents = File.ReadAllText(path);
		contents.ShouldNotContain("token-1");
		JsonNode.Parse(contents)!["mcpServers"]!["pact"]!["headers"]!["Authorization"]!
			.GetValue<string>().ShouldBe("Bearer ${PACT_AGENT_CONTROL_TOKEN}");
		injection.EnvironmentVariables["PACT_AGENT_CONTROL_TOKEN"].ShouldBe("token-1");
	}

	[Test]
	public void Create_SharesOneConfigFileAcrossSessions()
	{
		var first = AgentControlLaunchInjection.Create(
			ClaudeTemplate,
			[],
			_configurationDirectory,
			"session-1",
			new Uri("http://127.0.0.1:5000/mcp/"),
			"token-1");
		var second = AgentControlLaunchInjection.Create(
			ClaudeTemplate,
			[],
			_configurationDirectory,
			"session-2",
			new Uri("http://127.0.0.1:5000/mcp/"),
			"token-2");

		second.Arguments[1].ShouldBe(first.Arguments[1]);
		second.EnvironmentVariables["PACT_AGENT_CONTROL_TOKEN"].ShouldBe("token-2");
	}

	[Test]
	public void Create_WritesNoConfigFileWhenTheTemplateDoesNotAskForOne()
	{
		AgentControlLaunchInjection.Create(
			CodexTemplate,
			[],
			_configurationDirectory,
			"session-1",
			new Uri("http://127.0.0.1:5000/mcp/"),
			"token-1");

		File.Exists(Path.Combine(_configurationDirectory, "pact-mcp.json")).ShouldBeFalse();
	}

	[Test]
	public void Create_PutsTheEndpointInArgumentsAndTheTokenInTheEnvironment()
	{
		var injection = AgentControlLaunchInjection.Create(
			CodexTemplate,
			[],
			_configurationDirectory,
			"session-1",
			new Uri("http://127.0.0.1:5000/mcp/"),
			"token-1");

		injection.Arguments.ShouldContain("mcp_servers.pact.url=http://127.0.0.1:5000/mcp/");
		injection.Arguments.ShouldNotContain(argument => argument.Contains("token-1", StringComparison.Ordinal));
		var variableName = injection.Arguments.Single(
			argument => argument.StartsWith("mcp_servers.pact.bearer_token_env_var=", StringComparison.Ordinal))
			.Split('=')[1];
		injection.EnvironmentVariables[variableName].ShouldBe("token-1");
		injection.EnvironmentVariables["PACT_SESSION_ID"].ShouldBe("session-1");
	}

	[Test]
	public void Create_GivesNoToolsWhenTheProfileHasNoTemplate()
	{
		var injection = AgentControlLaunchInjection.Create(
			null,
			[],
			_configurationDirectory,
			"session-1",
			new Uri("http://127.0.0.1:5000/mcp/"),
			"token-1");

		injection.Arguments.ShouldBeEmpty();
		injection.EnvironmentVariables.ShouldBeEmpty();
		File.Exists(Path.Combine(_configurationDirectory, "pact-mcp.json")).ShouldBeFalse();
	}

	[Test]
	public void Create_RewritesTheConfigWhenTheEndpointMoves()
	{
		AgentControlLaunchInjection.Create(
			ClaudeTemplate,
			[],
			_configurationDirectory,
			"session-1",
			new Uri("http://127.0.0.1:5000/mcp/"),
			"token-1");
		var second = AgentControlLaunchInjection.Create(
			ClaudeTemplate,
			[],
			_configurationDirectory,
			"session-1",
			new Uri("http://127.0.0.1:5001/mcp/"),
			"token-2");

		var path = second.Arguments[1];
		JsonNode.Parse(File.ReadAllText(path))!["mcpServers"]!["pact"]!["url"]!
			.GetValue<string>().ShouldBe("http://127.0.0.1:5001/mcp/");
	}

	[Test]
	public void Create_keeps_instruction_arguments_without_an_mcp_template()
	{
		var instructionArguments = new[]
		{
			"--append-system-prompt",
			"""C:\Pact Root\$cash`tick's "quoted"\PactCommonSkill.md\"""
		};

		LaunchInjection injection = AgentControlLaunchInjection.Create(
			null,
			instructionArguments,
			_configurationDirectory,
			"session-1",
			new Uri("http://127.0.0.1:5000/mcp/"),
			token: null);

		injection.Arguments.ShouldBe(instructionArguments);
		injection.EnvironmentVariables.ShouldBeEmpty();
	}
}
