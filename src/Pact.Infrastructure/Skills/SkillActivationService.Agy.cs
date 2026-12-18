using System.Text.Json.Nodes;
using Pact.Core.Agents;

namespace Pact.Infrastructure.Skills;

public sealed partial class SkillActivationService
{
	private string AgySkillsPath(string? project) => project == null
		? Path.Combine(_userHome, ".gemini", "config", "skills.json")
		: Path.Combine(project, ".agents", "skills.json");

	// Agy skips Windows directory junctions. Its native manifest accepts a direct
	// path to each package, including packages outside the workspace.
	private SkillActivationPreview PrepareAgyEntry(SkillMatrixEdit edit, IReadOnlyList<AgentProfileRecord> profiles,
		Func<string, string?> read)
	{
		var config = SkillCatalogService.ResolveManifest(AgySkillsPath(edit.ProjectDirectory));
		var old = read(config);
		var document = ParseObject(old);
		var directory = ResolveDirectory(Path.GetDirectoryName(edit.SkillFile)!);
		var entries = document["entries"]?.AsArray() ?? [];
		var matches = entries.OfType<JsonObject>().Where(entry => PathsEqual.Equals(AgyEntryDirectory(entry, config), directory)).ToArray();
		var changed = false;
		if (edit.Mode == SkillMode.Enabled && matches.Length == 0)
		{
			if (!File.Exists(Path.Combine(directory, "SKILL.md")))
			{
				throw new InvalidOperationException($"Missing skill package: {directory}");
			}
			entries.Add(new JsonObject { ["path"] = directory });
			document["entries"] ??= entries;
			changed = true;
		}
		else if (edit.Mode != SkillMode.Enabled)
		{
			foreach (var entry in matches)
			{
				changed |= entries.Remove(entry);
			}
		}
		var folder = Path.GetFileName(directory);
		if (edit.Mode == SkillMode.Enabled && document["exclude"] is JsonArray exclude)
		{
			foreach (var item in exclude.OfType<JsonValue>().Where(item => item.TryGetValue<string>(out var name)
				&& (PathsEqual.Equals(name, folder) || PathsEqual.Equals(name, edit.SkillName))).ToArray())
			{
				changed |= exclude.Remove(item);
			}
		}
		var affected = profiles.Append(edit.Profile).Where(p => p.Kind == AgentKind.Agy).DistinctBy(p => p.Id);
		return new(config, affected.Select(p => p.DisplayName).ToArray(), old, changed ? document.ToJsonString(Indented) : old,
			null, _storage, SkillMatrixPolicy.ManifestKey(edit.SkillFile));
	}

	private string? AgyEntryDirectory(JsonObject entry, string config)
	{
		if (entry["path"] is not JsonValue value || !value.TryGetValue<string>(out var path) || string.IsNullOrWhiteSpace(path))
		{
			return null;
		}
		return ResolveDirectory(path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal)
			? Path.Combine(_userHome, path[2..]) : Path.GetFullPath(path, Path.GetDirectoryName(config)!));
	}

	private HashSet<string> AgyPackages(string? project, NativeInspection inspection)
	{
		var path = SkillCatalogService.ResolveManifest(AgySkillsPath(project));
		if (inspection.AgyEntries.TryGetValue(path, out var cached))
		{
			return cached;
		}
		var packages = new HashSet<string>(PathsEqual);
		if (inspection.JsonConfig(path)["entries"] is JsonArray entries)
		{
			foreach (var entry in entries.OfType<JsonObject>())
			{
				if (AgyEntryDirectory(entry, path) is { } directory && File.Exists(Path.Combine(directory, "SKILL.md")))
				{
					packages.Add(directory);
				}
			}
		}
		inspection.AgyEntries.Add(path, packages);
		return packages;
	}

	internal IEnumerable<string> AgyEntryRoots(string? project)
	{
		var inspection = new NativeInspection();
		return AgyPackages(null, inspection).Concat(project == null ? [] : AgyPackages(project, inspection)).Distinct(PathsEqual);
	}
}
