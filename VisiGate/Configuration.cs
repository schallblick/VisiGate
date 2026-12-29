using Dalamud.Configuration;

namespace VisiGate;

[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;

    /// <summary>
    /// Default expansion filter (-1 = Latest expansion available, 0 = All expansions, or ExVersion RowId + 1).
    /// </summary>
    public int DefaultExpansionFilter { get; set; } = -1;

    /// <summary>
    /// Show already-cleared duties in the main checklist.
    /// </summary>
    public bool ShowClearedDuties { get; set; } = true;

    /// <summary>
    /// Default to showing only locked / missing duties in the Roulette &amp; Endgame Checklist.
    /// </summary>
    public bool ChecklistMissingOnlyByDefault { get; set; } = false;

    /// <summary>
    /// Allow polite background lookup of online XIVGear prog/baseline gear levels to enrich recommended learning iLvls.
    /// </summary>
    public bool EnableOnlineLearningIlvlHints { get; set; } = true;

    /// <summary>
    /// Allow polite, locally cached (7-day) lookups against FFXIV ConsoleGamesWiki for unlock quests and unlock notes.
    /// </summary>
    public bool EnableWikiUnlockLookups { get; set; } = true;

    /// <summary>
    /// Dismiss the optional companion notice when VisiBiS is not installed.
    /// </summary>
    public bool DismissVisiBiSNotice { get; set; } = false;
}
