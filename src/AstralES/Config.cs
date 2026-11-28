using Dalamud.Configuration;

namespace AstralES;

/// <summary>
/// What each player wants in Spanish, saved by Dalamud in pluginConfigs/AstralES.json. Fields, not
/// properties, so the window can hand them to its toggles by reference.
/// </summary>
[Serializable]
public sealed class Config : IPluginConfiguration
{
    public int Version { get; set; }

    /// <summary>Everything at once; the categories below keep their value while this is off.</summary>
    public bool Enabled = true;

    /// <summary>The action and trait tooltip (ActionDetail).</summary>
    public bool Actions = true;

    /// <summary>The text tooltip of buffs and debuffs.</summary>
    public bool Statuses = true;

    /// <summary>Quest and cutscene lines, duty list, journal, battle talk (msq/es and npc.tsv).</summary>
    public bool Story = true;

    /// <summary>Window text: the Addon sheet, msq/ui labels and the interface hints of Lines.Interface/MainCommand.</summary>
    public bool Interface = true;

    /// <summary>System messages in the chat and the toasts in the middle of the screen.</summary>
    public bool System = true;

    /// <summary>Not saved: /xllog fills up fast, so it starts off every session. Acts at once, without "Aplicar".</summary>
    [NonSerialized]
    public bool Diagnostics;

    public bool On(bool category) => Enabled && category;

    // The switches that wait for "Aplicar". Private, so Dalamud does not save it twice.
    private (bool, bool, bool, bool, bool, bool) Choices
    {
        get => (Enabled, Actions, Statuses, Story, Interface, System);
        set => (Enabled, Actions, Statuses, Story, Interface, System) = value;
    }

    public Config Clone() => (Config)MemberwiseClone();

    public bool SameChoices(Config other) => Choices == other.Choices;

    public void CopyChoices(Config other) => Choices = other.Choices;
}
