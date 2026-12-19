using System.Text.RegularExpressions;
using Pact.Core.Agents;
using Pact.Infrastructure.Skills;

namespace Pact.Infrastructure.Sessions;

/// <summary>Creates an independent native conversation in the destination profile for an explicit handoff.</summary>
public sealed partial class ConversationTransfer : IDisposable
{
	private readonly string _path;
	private bool _accepted;

	private ConversationTransfer(Guid id, string path)
	{
		Id = id;
		_path = path;
	}

	/// <summary>New native conversation ID to store with the destination session.</summary>
	public Guid Id { get; }

	/// <summary>Retains the native history once Pact has saved the destination tab.</summary>
	public void Accept() => _accepted = true;

	/// <summary>Rolls back the new file if registration failed or the source tab changed.</summary>
	public void Dispose()
	{
		if (!_accepted)
		{
			File.Delete(_path);
			_accepted = true;
		}
	}

	/// <summary>Only direct CLI profiles have a verifiable history location.</summary>
	public static bool Supports(AgentProfileRecord profile) =>
		profile is not null && SkillActivationService.MatchesNativeExecutable(profile)
		&& (profile.Kind != AgentKind.Agy || string.IsNullOrWhiteSpace(profile.NativeConfigDirectory)
			&& !UnsupportedAgyScope().IsMatch(profile.CommandTemplate)
			&& !UnsupportedAgyScope().IsMatch(profile.ResumeCommandTemplate ?? ""))
		&& (string.IsNullOrWhiteSpace(profile.NativeConfigDirectory) || Path.IsPathFullyQualified(profile.NativeConfigDirectory));

	/// <summary>Reads a stable snapshot and publishes it under a new ID. A live process takes precedence over a previously saved ID.</summary>
	public static ConversationTransfer Copy(AgentProfileRecord source, AgentProfileRecord target, string workingDirectory,
		int? processId, Guid? savedId, CancellationToken cancellationToken) =>
		CopyLocal(source, target, workingDirectory, processId, savedId, null, cancellationToken);

	/// <summary>Copies using the supplied local Antigravity data directory, or the current user's CLI home when omitted.</summary>
	public static ConversationTransfer CopyLocal(AgentProfileRecord source, AgentProfileRecord target, string workingDirectory,
		int? processId, Guid? savedId, string? agyHome, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(source);
		ArgumentNullException.ThrowIfNull(target);
		if (!Supports(source) || !Supports(target))
		{
			throw new InvalidOperationException("Transfer requires local Codex, Claude or Antigravity CLI profiles.");
		}

		cancellationToken.ThrowIfCancellationRequested();
		agyHome ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "antigravity-cli");
		var home = source.Kind == AgentKind.Agy ? agyHome : ProfileHome(source);
		var id = processId is int pid ? LiveConversation.Find(source.Kind, home, pid) : savedId
			?? throw new InvalidOperationException("This session has no saved conversation ID.");
		var messages = source.Kind == AgentKind.Agy
			? AgyConversation.Read(Path.Combine(home, "conversations", $"{id}.db"), id, cancellationToken)
			: ReadJson(source.Kind, home, workingDirectory, id, cancellationToken);

		var now = DateTimeOffset.Now;
		var newId = Guid.CreateVersion7();
		var (folder, name) = target.Kind switch
		{
			AgentKind.Agy => (Path.Combine(agyHome, "conversations"), $"{newId}.db"),
			AgentKind.Claude => (ClaudeProject(ProfileHome(target), workingDirectory), $"{newId}.jsonl"),
			_ => (Path.Combine(ProfileHome(target), "sessions", now.ToString("yyyy/MM/dd", System.Globalization.CultureInfo.InvariantCulture)),
				FormattableString.Invariant($"rollout-{now:yyyy-MM-ddTHH-mm-ss}-{newId}.jsonl"))
		};
		Directory.CreateDirectory(folder);
		var temporary = Path.Combine(folder, name + ".tmp");
		File.Open(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None).Dispose();
		try
		{
			if (target.Kind == AgentKind.Agy)
			{
				AgyConversation.Write(temporary, messages, workingDirectory, newId, cancellationToken);
			}
			else
			{
				using var output = new StreamWriter(File.Open(temporary, FileMode.Open, FileAccess.Write, FileShare.None));
				ConversationHistory.Write(output, messages, target.Kind, workingDirectory, newId, cancellationToken);
			}

			cancellationToken.ThrowIfCancellationRequested();
			var finalPath = Path.Combine(folder, name);
			File.Move(temporary, finalPath);
			return new ConversationTransfer(newId, finalPath);
		}
		finally
		{
			File.Delete(temporary);
		}
	}

	private static List<ConversationHistory.Message> ReadJson(AgentKind kind, string home, string directory, Guid id, CancellationToken token)
	{
		var path = kind == AgentKind.Claude
			? Path.Combine(ClaudeProject(home, directory), $"{id}.jsonl")
			: FindCodexLog(home, id) ?? throw new FileNotFoundException($"Cannot find Codex conversation {id}.");
		using var input = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
		var length = input.Length;
		using var reader = new StreamReader(input);
		var messages = ConversationHistory.Read(reader, kind, token);
		return length == input.Length ? messages
			: throw new IOException("The conversation changed while reading. Wait for the agent to finish and retry.");
	}

	[GeneratedRegex("""(?:^|\s)["']?--?(?:remote-agent|project|new-project)(?:["']|\s|=|$)""")]
	private static partial Regex UnsupportedAgyScope();

	internal static string? FindCodexLog(string home, Guid id) =>
		Directory.EnumerateFiles(Path.Combine(home, "sessions"), $"rollout-*-{id}.jsonl", SearchOption.AllDirectories)
			.SingleOrDefault();

	/// <summary>Returns the current CLI thread only if the terminal tree owns exactly one user thread.</summary>
	public static Guid? TryFindCodexThread(AgentProfileRecord profile, int processId)
	{
		ArgumentNullException.ThrowIfNull(profile);
		if (profile.Kind != AgentKind.Codex || !Supports(profile))
		{
			return null;
		}
		try
		{
			return LiveConversation.Find(AgentKind.Codex, ProfileHome(profile), processId);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
			or System.Text.Json.JsonException)
		{
			return null;
		}
	}

	private static string ProfileHome(AgentProfileRecord profile)
	{
		var user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
		var directory = SkillActivationService.NativeDirectoryOverride(profile, user);
		return string.IsNullOrWhiteSpace(directory)
			? Path.Combine(user, profile.Kind == AgentKind.Codex ? ".codex" : ".claude")
			: Path.GetFullPath(directory);
	}

	private static string ClaudeProject(string home, string directory) =>
		Path.Combine(home, "projects", ProjectSeparator().Replace(Path.TrimEndingDirectorySeparator(directory), "-"));

	[GeneratedRegex("[^a-zA-Z0-9]")]
	private static partial Regex ProjectSeparator();
}
