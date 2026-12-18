using System.Text.Json;
using System.Text.Json.Nodes;
using Pact.Core.Agents;

namespace Pact.Presentation.Settings.ViewModels;

/// <summary>One launch-profile tab, backed by an entry in shell-profiles.json.</summary>
public sealed class ShellProfileItemViewModel : SettingsItemViewModelBase
{
	private readonly JsonObject _node;
	private string _id;
	private AgentKind _kind;
	private string _displayName;
	private string _commandTemplate;
	private string? _resumeCommandTemplate;
	private string _defaultShell;
	private string? _nativeConfigDirectory;
	private const string Untested = "Launch, restore and MCP connection: Not tested.";
	private bool _checking;
	private bool? _advancedSettingsExpanded;

	/// <summary>Creates an item over its JSON node.</summary>
	public ShellProfileItemViewModel(JsonObject node)
	{
		ArgumentNullException.ThrowIfNull(node);
		_node = node;
		_id = (string?)node["id"] ?? string.Empty;
		_kind = ParseKind((string?)node["kind"]);
		_displayName = (string?)node["displayName"] ?? string.Empty;
		_commandTemplate = (string?)node["commandTemplate"] ?? string.Empty;
		_resumeCommandTemplate = (string?)node["resumeCommandTemplate"];
		_defaultShell = (string?)node["defaultShell"] ?? string.Empty;
		_nativeConfigDirectory = (string?)node["nativeConfigDirectory"];
	}

	/// <inheritdoc />
	public override JsonObject Node => _node;

	/// <summary>Options for the "Agent kind" combo box; same list for every instance.</summary>
	public IReadOnlyList<AgentKind> KindOptions { get; } = [AgentKind.Codex, AgentKind.Claude, AgentKind.Agy, AgentKind.Pwsh, AgentKind.Custom];

	/// <summary>Optional native agent configuration root shared by launches and the skill editor.</summary>
	public string? NativeConfigDirectory
	{
		get => _nativeConfigDirectory;
		set
		{
			if (SetField(ref _nativeConfigDirectory, value))
			{
				ProfileChanged();
			}
		}
	}

	/// <summary>Most recent user-requested check for the current editor values.</summary>
	public string Diagnostics
	{
		get;
		private set => SetField(ref field, value);
	} = Untested;

	/// <summary>Prevents overlapping launch and diagnostic actions for this profile.</summary>
	public bool CanCheck => !_checking;

	/// <summary>Checks the current values and drops results if the user edits them during the check.</summary>
	public async Task CheckAsync(Func<AgentProfileRecord, CancellationToken, Task<string>> check, CancellationToken token)
	{
		ArgumentNullException.ThrowIfNull(check);
		if (_checking)
		{
			return;
		}

		var profile = ToProfile();
		_checking = true;
		OnPropertyChanged(nameof(CanCheck));
		Diagnostics = "Checking profile…";
		try
		{
			var result = await check(profile, token);
			if (profile == ToProfile())
			{
				Diagnostics = result;
			}
		}
		finally
		{
			_checking = false;
			OnPropertyChanged(nameof(CanCheck));
			if (Diagnostics == "Checking profile…")
			{
				Diagnostics = Untested;
			}
		}
	}

	/// <summary>Snapshots the editable profile for an explicit diagnostic or skill operation.</summary>
	public AgentProfileRecord ToProfile() =>
		new(Id, Kind, DisplayName, CommandTemplate, ResumeCommandTemplate, DefaultShell)
		{
			NativeConfigDirectory = string.IsNullOrWhiteSpace(NativeConfigDirectory) ? null : NativeConfigDirectory.Trim()
		};

	private string? PresetCommand => Kind switch
	{
		AgentKind.Codex => "codex",
		AgentKind.Claude => "claude",
		AgentKind.Agy => "agy",
		AgentKind.Pwsh => "pwsh",
		_ => null
	};

	private string? PresetResumeCommand => Kind switch
	{
		AgentKind.Codex => "codex resume",
		AgentKind.Claude => "claude --resume",
		AgentKind.Agy => "agy --continue",
		_ => null
	};

	private string? PresetOption => Kind switch
	{
		AgentKind.Codex => "--approve-for-me",
		AgentKind.Claude => "--permission-mode auto",
		AgentKind.Agy => "--mode plan",
		AgentKind.Pwsh => "-NoProfile",
		_ => null
	};

	/// <summary>Shows a switch only for exact, supported launch commands.</summary>
	public bool HasPreset => PresetCommand is not null &&
		(CommandTemplate == PresetCommand || CommandTemplate == $"{PresetCommand} {PresetOption}");

	/// <summary>Shows custom commands by default and remembers the user's choice while editing this profile.</summary>
	public bool AdvancedSettingsExpanded
	{
		get => _advancedSettingsExpanded ?? !HasPreset;
		set => SetField(ref _advancedSettingsExpanded, value);
	}

	/// <summary>Describes the effect on newly launched terminals.</summary>
	public string PresetOptionLabel => Kind switch
	{
		AgentKind.Codex => "Use automatic approval review for new sessions",
		AgentKind.Claude => "Use auto permission mode for new sessions",
		AgentKind.Agy => "Start new Antigravity sessions in plan mode",
		AgentKind.Pwsh => "Start without loading the PowerShell profile",
		_ => string.Empty
	};

	/// <summary>Applies or removes the preset's launch option without changing resume commands.</summary>
	public bool PresetOptionEnabled
	{
		get => HasPreset && CommandTemplate != PresetCommand;
		set
		{
			if (HasPreset && value != PresetOptionEnabled)
			{
				CommandTemplate = value ? $"{PresetCommand} {PresetOption}" : PresetCommand!;
			}
		}
	}

	private void ProfileChanged()
	{
		Diagnostics = Untested;
		OnPropertyChanged(nameof(HasPreset));
		if (_advancedSettingsExpanded is null)
		{
			OnPropertyChanged(nameof(AdvancedSettingsExpanded));
		}
		OnPropertyChanged(nameof(PresetOptionEnabled));
		OnPropertyChanged(nameof(PresetOptionLabel));
		RaiseChanged();
	}

	/// <summary>Stable key referenced by sessions; must survive profile edits.</summary>
	public string Id
	{
		get => _id;
		set
		{
			if (SetField(ref _id, value))
			{
				OnPropertyChanged(nameof(TabHeader));
				ProfileChanged();
			}
		}
	}

	/// <summary>
	/// Agent this profile launches, which selects its terminal compatibility behavior.
	/// </summary>
	public AgentKind Kind
	{
		get => _kind;
		set
		{
			var usePreset = HasPreset || string.IsNullOrWhiteSpace(CommandTemplate);
			var useResumePreset = string.IsNullOrEmpty(ResumeCommandTemplate)
				|| ResumeCommandTemplate == PresetResumeCommand;
			if (SetField(ref _kind, value))
			{
				if (usePreset && PresetCommand is { } executable)
				{
					CommandTemplate = executable;
					if (useResumePreset)
					{
						ResumeCommandTemplate = PresetResumeCommand;
					}
					DefaultShell = string.IsNullOrWhiteSpace(DefaultShell) ? "pwsh" : DefaultShell;
				}
				ProfileChanged();
			}
		}
	}

	/// <summary>Label shown in launch menus.</summary>
	public string DisplayName
	{
		get => _displayName;
		set
		{
			if (SetField(ref _displayName, value))
			{
				OnPropertyChanged(nameof(TabHeader));
				RaiseChanged();
			}
		}
	}

	/// <summary>Command line used to start a fresh session.</summary>
	public string CommandTemplate
	{
		get => _commandTemplate;
		set
		{
			if (SetField(ref _commandTemplate, value))
			{
				ProfileChanged();
			}
		}
	}

	/// <summary>Empty means "not set"; <see cref="WriteTo"/> removes the property in that case.</summary>
	public string? ResumeCommandTemplate
	{
		get => _resumeCommandTemplate;
		set
		{
			if (SetField(ref _resumeCommandTemplate, value))
			{
				ProfileChanged();
			}
		}
	}

	/// <summary>Shell executable the command is launched through.</summary>
	public string DefaultShell
	{
		get => _defaultShell;
		set
		{
			if (SetField(ref _defaultShell, value))
			{
				ProfileChanged();
			}
		}
	}

	/// <inheritdoc />
	public override string TabHeader
	{
		get
		{
			var name = !string.IsNullOrWhiteSpace(DisplayName)
				? DisplayName
				: !string.IsNullOrWhiteSpace(Id) ? Id : "(new profile)";
			return IsItemDirty ? $"{name} •" : name;
		}
	}

	internal override void WriteTo()
	{
		_node["id"] = Id;
		_node["kind"] = JsonNamingPolicy.CamelCase.ConvertName(Kind.ToString());
		_node["displayName"] = DisplayName;
		_node["commandTemplate"] = CommandTemplate;
		if (string.IsNullOrEmpty(ResumeCommandTemplate))
		{
			_node.Remove("resumeCommandTemplate");
		}
		else
		{
			_node["resumeCommandTemplate"] = ResumeCommandTemplate;
		}

		_node["defaultShell"] = DefaultShell;
		if (string.IsNullOrWhiteSpace(NativeConfigDirectory))
		{
			_node.Remove("nativeConfigDirectory");
		}
		else
		{
			_node["nativeConfigDirectory"] = NativeConfigDirectory.Trim();
		}
		// The launch arguments that connect a session to Pact follow the agent kind, so a
		// stale per-profile override must not survive here.
		_node.Remove("agentControlArgumentTemplate");
	}

	private static AgentKind ParseKind(string? value)
		=> !string.IsNullOrEmpty(value) && Enum.TryParse(value, ignoreCase: true, out AgentKind kind)
			? kind
			: AgentKind.Custom;
}
