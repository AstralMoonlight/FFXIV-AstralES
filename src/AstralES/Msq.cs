using System.Reflection;
using System.Text.RegularExpressions;
using Dalamud.Game;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.Chat;
using Dalamud.Game.Gui.Toast;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Plugin.Services;
using Dalamud.Utility;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using FFXIVClientStructs.FFXIV.Component.GUI;
using FFXIVClientStructs.FFXIV.Component.Text;
using Lumina.Excel;
using Lumina.Text.ReadOnly;

namespace AstralES;

/// <summary>
/// Main scenario text (msq/es, embedded): swaps the strings any window receives, before it lays
/// itself out, the same way the action tooltip is handled.
/// <para>
/// The windows get the text already resolved (the character's name, the gender variant), so a line
/// is recognised by its resolved English: for every translated key, the English row of that key is
/// read from the game and both it and the Spanish are evaluated for the current character. The
/// table is built on first use after login and rebuilt on the next login.
/// </para>
/// </summary>
public sealed unsafe class Msq : IDisposable
{
    // Windows whose leftover English is worth reporting; every other window is still translated.
    private static readonly string[] Dialogue = ["Talk", "TalkSubtitle"];

    // "(-Grizzled Passenger-)Hello" shows "Grizzled Passenger" as the speaker and "Hello" as the line.
    // The duty list and the journal read their text from the game's global string arrays, not from
    // their AtkValues: those arrays are translated just before the window updates from them.
    private static readonly Dictionary<string, StringArrayType> Arrays = new()
    {
        ["_ToDoList"] = StringArrayType.ToDoList,
        ["Journal"] = StringArrayType.Journal,
        ["JournalDetail"] = StringArrayType.Journal,
    };

    private static readonly Regex SpeakerPrefix = new(@"^\(-(.*?)-\)", RegexOptions.Compiled);
    private static readonly Regex Counter = new(@"\s+\d+/\d+$", RegexOptions.Compiled);
    private static readonly Regex GlobalNumber = new(@"\bgnum(\d+)", RegexOptions.Compiled);

    private readonly IAddonLifecycle lifecycle;
    private readonly IChatGui chat;
    private readonly IToastGui toasts;
    private readonly IClientState clientState;
    private readonly IDataManager data;
    private readonly ISeStringEvaluator evaluator;
    private readonly IPluginLog log;
    private readonly Config config;

    // Resolved English (plain, normalised) → resolved Spanish. Speaker labels go in the same table;
    // window labels (msq/ui) go in their own, since each follows its own switch in the options.
    private Dictionary<string, ReadOnlySeString>? table;
    private Dictionary<string, ReadOnlySeString>? labels;

    // Before login (title screen, character select) only the plain ones apply: they need no character.
    private Dictionary<string, ReadOnlySeString>? lobby;
    private Dictionary<string, ReadOnlySeString>? lobbyLabels;
    private readonly HashSet<string> reported = [];

    // Global parameters the game has not set (gnum74 stays unset after login). The evaluator reads
    // them as 0 but logs an error for each one, so Build writes the 0 in itself.
    private readonly HashSet<int> unset = [];
    private int globalCount;

    // Lines that failed to evaluate in the last Build, the first of them, and how many Builds ran.
    private int failures;
    private string? firstFailure;
    private int builds;

    // Spanish for AtkValues the game does not own, in native memory. Never freed: the window may keep the pointer.
    private readonly Dictionary<ReadOnlySeString, nint> native = [];

    // Spanish already written into a subtitle node: the next frame finds it there and must not report it.
    private readonly HashSet<string> drawn = [];

    // Duty list and journal entries this class replaced, with the English that was there: "Aplicar"
    // puts it back. The game rewrites these arrays only when a quest changes.
    private readonly Dictionary<(StringArrayType Array, int Index), (byte[] English, byte[] Spanish)> replaced = [];

    public Msq(IAddonLifecycle lifecycle, IChatGui chat, IToastGui toasts, IClientState clientState, IDataManager data, ISeStringEvaluator evaluator,
        IPluginLog log, Config config)
    {
        this.lifecycle = lifecycle;
        this.chat = chat;
        this.toasts = toasts;
        this.clientState = clientState;
        this.data = data;
        this.evaluator = evaluator;
        this.log = log;
        this.config = config;

        // Every window: a line is recognised by its text, not by where it shows up, so the cutscene
        // subtitles, the answer lists and whatever else carries quest text are all covered.
        lifecycle.RegisterListener(AddonEvent.PreSetup, OnAddon);
        lifecycle.RegisterListener(AddonEvent.PreRefresh, OnAddon);
        lifecycle.RegisterListener(AddonEvent.PreDraw, ["TalkSubtitle", "_BattleTalk"], OnSubtitleDraw);
        lifecycle.RegisterListener(AddonEvent.PreRequestedUpdate, Arrays.Keys, OnArrayUpdate);
        chat.CheckMessageHandled += OnChat;
        toasts.Toast += OnToast;
        toasts.QuestToast += OnQuestToast;
        toasts.ErrorToast += OnErrorToast;
        clientState.Login += Reset;
    }

    private void Reset() => table = labels = null;

    /// <summary>
    /// The Spanish of a resolved English text, looked up only in the tables the caller allows:
    /// quest lines first, as before the split, then window labels.
    /// </summary>
    private bool Find(string plain, bool story, bool windows, out ReadOnlySeString spanish)
    {
        var (lines, ui) = Lookup();
        spanish = default;
        return (story && lines.TryGetValue(plain, out spanish)) || (windows && ui.TryGetValue(plain, out spanish));
    }

    // Login fires on the loading screen, before the game fills the character's global parameters
    // (Grand Company ranks, gnum52–54): a table built then resolves them as 0, misses those lines
    // and floods /xllog with "uninitialized global parameter". Until then only the plain labels apply.
    private (Dictionary<string, ReadOnlySeString> Story, Dictionary<string, ReadOnlySeString> Labels) Lookup()
    {
        if (table is not null && labels is not null)
            return (table, labels);

        var module = RaptureTextModule.Instance();

        if (!clientState.IsLoggedIn || module is null)
            return Lobby();

        ref var parameters = ref module->TextModule.MacroDecoder.GlobalParameters;

        if (parameters.LongCount <= 51 || parameters[51].Type == TextParameterType.Uninitialized)
            return Lobby();

        globalCount = (int)parameters.LongCount;
        unset.Clear();

        for (var i = 0; i < globalCount; i++)
        {
            if (parameters[i].Type == TextParameterType.Uninitialized)
                unset.Add(i);
        }

        // Built once per login, even if it fails: a failure retried on every window, chat line and
        // toast re-evaluated every line each time and dropped the game to 0 fps (2026-11-13).
        try
        {
            table = Build();
            labels = Plain([], true);
        }
        catch (Exception ex)
        {
            log.Error(ex, "MSQ: no se pudo armar la tabla; queda en inglés hasta el próximo inicio de sesión");
            table ??= [];
            labels ??= [];
        }

        return (table, labels);
    }

    private (Dictionary<string, ReadOnlySeString>, Dictionary<string, ReadOnlySeString>) Lobby() =>
        (lobby ??= Plain([], false), lobbyLabels ??= Plain([], true));

    private void OnAddon(AddonEvent type, AddonArgs args)
    {
        if (!config.On(config.Story) && !config.On(config.Interface))
            return;

        try
        {
            var (address, count) = args switch
            {
                AddonSetupArgs s => (s.AtkValues, s.AtkValueCount),
                AddonRefreshArgs r => (r.AtkValues, r.AtkValueCount),
                _ => (nint.Zero, 0u),
            };

            if (address == nint.Zero)
                return;

            var values = (AtkValue*)address;
            var story = config.On(config.Story);
            var windows = config.On(config.Interface);

            for (var i = 0; i < count; i++)
            {
                var value = &values[i];

                if (value->Type is not (AtkValueType.String or AtkValueType.ManagedString or AtkValueType.ConstString)
                    || !value->String.HasValue)
                    continue;

                var text = value->String.AsReadOnlySeStringSpan();
                var plain = Normalize(text.ExtractText());

                if (plain.Length == 0)
                    continue;

                if (config.Diagnostics && plain.Any(char.IsLetter))
                    Report($"[diag] {args.AddonName}[{i}]: {text.ToMacroString()}");

                if (Find(plain, story, windows, out var spanish))
                {
                    if (text.Data.SequenceEqual(spanish.Data.Span))
                        continue;

                    // A String the game does not own (sheet text) may be kept by pointer after setup
                    // (the Glamour Dresser job list): a managed copy is freed and the list shows garbage.
                    if (value->Type == AtkValueType.ManagedString)
                        value->SetManagedString([.. spanish.Data.Span, 0]);
                    else
                        value->String = (byte*)Native(spanish);
                }
                else if (story && Dialogue.Contains(args.AddonName) && plain.Length > 20)
                {
                    Report($"Sin traducir (MSQ): {plain}");
                }
            }
        }
        catch (Exception ex)
        {
            // A dialogue box must never take the game down: log once and leave it in English.
            if (reported.Add("msq-error"))
                log.Error(ex, "MSQ translation failed");
        }
    }

    private void OnArrayUpdate(AddonEvent type, AddonArgs args)
    {
        var story = config.On(config.Story);
        var windows = config.On(config.Interface);

        if ((!story && !windows) || !clientState.IsLoggedIn)
            return;

        try
        {
            var array = Arrays[args.AddonName];
            var strings = AtkStage.Instance()->GetStringArrayData(array);

            for (var i = 0; strings is not null && i < strings->Size; i++)
            {
                var value = strings->StringArray[i];

                if (value.Value is null)
                    continue;

                var text = value.AsReadOnlySeStringSpan().ExtractText();
                var plain = Normalize(text);
                byte[]? written = null;

                if (config.Diagnostics && plain.Any(char.IsLetter))
                    Report($"[diag] {args.AddonName} arreglo[{i}]: {value.AsReadOnlySeStringSpan().ToMacroString()}");

                if (Find(plain, story, windows, out var spanish))
                    written = spanish.Data.ToArray();
                // Kill objectives carry their count in the same string: "Slay ground squirrels. 0/3".
                else if (Counter.Match(text) is { Success: true } counter && Find(Normalize(text[..counter.Index]), story, windows, out spanish))
                    written = ReadOnlySeString.FromMacroString(spanish.ToMacroString() + counter.Value).Data.ToArray();

                if (written is null)
                    continue;

                replaced[(array, i)] = (value.AsReadOnlySeStringSpan().Data.ToArray(), written);

                // managed: the array keeps its own copy; suppressUpdates: we are already inside the update.
                strings->SetValue(i, written, false, true, true);
            }
        }
        catch (Exception ex)
        {
            if (reported.Add("array-error"))
                log.Error(ex, "Duty list / journal translation failed");
        }
    }

    /// <summary>
    /// "Aplicar": the duty list and the journal go back to the English they had, and are told to
    /// update, so <see cref="OnArrayUpdate"/> translates again whatever the options still want.
    /// </summary>
    public void Refresh()
    {
        foreach (var array in Arrays.Values.Distinct())
        {
            var strings = AtkStage.Instance()->GetStringArrayData(array);

            if (strings is null || strings->Size == 0)
                continue;

            foreach (var ((type, i), (english, spanish)) in replaced)
            {
                // Only where our Spanish is still there: the game may have written something new since.
                if (type == array && i < strings->Size && strings->StringArray[i].Value is not null
                    && strings->StringArray[i].AsReadOnlySeStringSpan().Data.SequenceEqual(spanish))
                    strings->SetValue(i, english, false, true, true);
            }

            // Rewriting one entry, without suppressing updates, is what makes the windows read the array again.
            if (strings->StringArray[0].Value is not null)
                strings->SetValue(0, strings->StringArray[0].AsReadOnlySeStringSpan().Data.ToArray(), false, true, false);
        }

        replaced.Clear();
    }

    // System messages in the chat (LogMessage rows: "You have been eliminated and sent to spectator
    // mode."), recognised by their whole text like any window's. Only lines without a sender: what
    // players write ("Yes", "Cancel") must stay as they wrote it.
    private void OnChat(IHandleableChatMessage message)
    {
        if (!config.On(config.System) || message.Sender.ToString().Length != 0)
            return;

        try
        {
            var plain = Normalize(message.Message.ToString());

            if (config.Diagnostics)
                Report($"[diag] chat {message.LogKind}: {plain}");

            if (Find(plain, true, true, out var spanish))
                message.Message = spanish.ToDalamudString();
        }
        catch (Exception ex)
        {
            if (reported.Add("chat-error"))
                log.Error(ex, "Chat translation failed");
        }
    }

    // The big messages in the middle of the screen ("You have been eliminated and sent to spectator
    // mode."): the game hands each of the three kinds its text before showing it.
    private void OnToast(ref SeString message, ref ToastOptions options, ref bool isHandled) => SwapToast(ref message);

    private void OnQuestToast(ref SeString message, ref QuestToastOptions options, ref bool isHandled) => SwapToast(ref message);

    private void OnErrorToast(ref SeString message, ref bool isHandled) => SwapToast(ref message);

    private void SwapToast(ref SeString message)
    {
        if (!config.On(config.System))
            return;

        try
        {
            var plain = Normalize(message.TextValue);

            if (config.Diagnostics)
                Report($"[diag] toast: {plain}");

            if (Find(plain, true, true, out var spanish))
                message = spanish.ToDalamudString();
            else if (plain.Length > 20)
                Report($"Sin traducir (toast): {plain}");
        }
        catch (Exception ex)
        {
            if (reported.Add("toast-error"))
                log.Error(ex, "Toast translation failed");
        }
    }

    // The opening's "Hear... Feel... Think..." shows in TalkSubtitle, and the lines spoken mid-fight
    // ("Well done! We're almost there!") in _BattleTalk, which gets its text from
    // UIModule.ShowBattleTalk, not from its values. Both are swapped here in their text nodes, just before drawing.
    // ponytail: rewrites the node after layout (a longer line is not re-centred); drop this once
    // the diagnostics show the text arriving in AtkValues.
    private void OnSubtitleDraw(AddonEvent type, AddonArgs args)
    {
        if (!config.On(config.Story) || table is null)
            return;

        try
        {
            var addon = (AtkUnitBase*)args.Addon.Address;

            for (var i = 0; addon is not null && i < addon->UldManager.NodeListCount; i++)
            {
                var node = addon->UldManager.NodeList[i];

                if (node is null || node->Type != NodeType.Text)
                    continue;

                var textNode = (AtkTextNode*)node;
                var plain = Normalize(textNode->NodeText.StringPtr.AsReadOnlySeStringSpan().ExtractText());

                if (plain.Length == 0)
                    continue;

                if (config.Diagnostics)
                    Report($"[diag] {args.AddonName} nodo {node->NodeId}: {plain}");

                if (table.TryGetValue(plain, out var spanish))
                {
                    textNode->SetText([.. spanish.Data.Span, 0]);
                    drawn.Add(Normalize(spanish.ExtractText()));
                }
                // Battle lines from a sheet not loaded yet (neither quest nor duty text) show up here.
                else if (plain.Length > 20 && !drawn.Contains(plain))
                    Report($"Sin traducir ({args.AddonName}): {plain}");
            }
        }
        catch (Exception ex)
        {
            if (reported.Add("subtitle-error"))
                log.Error(ex, "Subtitle translation failed");
        }
    }

    // ponytail: evaluates every translated line at once (a few hundred today); build per quest on
    // demand once the table reaches tens of thousands of lines and login gets slow.
    private Dictionary<string, ReadOnlySeString> Build()
    {
        var result = new Dictionary<string, ReadOnlySeString>();
        var assembly = Assembly.GetExecutingAssembly();
        var lines = 0;
        Dictionary<string, ReadOnlySeString>? dutyRows = null;
        failures = 0;
        firstFailure = null;
        builds++;

        foreach (var resource in assembly.GetManifestResourceNames().Where(n => n.StartsWith("msq.")))
        {
            var sheet = SheetOf(resource);

            // Quest and cutscene sheets carry their key in column 0; a duty's battle lines are
            // InstanceContentTextData rows, keyed TEXT_DUTY<duty>_<row> by the extractor.
            var duty = sheet == "InstanceContentTextData";
            var english = duty
                ? dutyRows ??= data.GetExcelSheet<RawRow>(ClientLanguage.English, sheet)
                    .ToDictionary(r => r.RowId.ToString(), r => r.ReadStringColumn(0))
                : data.GetExcelSheet<RawRow>(ClientLanguage.English, sheet)
                    .ToDictionary(r => r.ReadStringColumn(0).ExtractText(), r => r.ReadStringColumn(1));

            using var reader = new StreamReader(assembly.GetManifestResourceStream(resource)!);

            foreach (var line in reader.ReadToEnd().Split('\n').Skip(1))
            {
                var parts = line.TrimEnd('\r').Split('\t');

                if (parts.Length != 2 || !english.TryGetValue(duty ? parts[0][DutyPrefix(resource).Length..] : parts[0], out var en))
                    continue;

                // A broken line (a macro the parser rejects) skips that line, not the whole table.
                try
                {
                    var enMacro = en.ToMacroString();
                    var enFilled = FillUnset(enMacro);
                    var enText = (enFilled == enMacro
                        ? evaluator.Evaluate(en, [], ClientLanguage.English)
                        : evaluator.EvaluateMacroString(enFilled, [], ClientLanguage.English)).ExtractText();
                    var esMacro = parts[1];

                    // The speaker label travels apart from the line: translate both, without the prefix.
                    if (SpeakerPrefix.Match(enText) is { Success: true } enSpeaker && SpeakerPrefix.Match(esMacro) is { Success: true } esSpeaker)
                    {
                        result.TryAdd(Normalize(enSpeaker.Groups[1].Value), Evaluate(esSpeaker.Groups[1].Value));
                        enText = enText[enSpeaker.Length..];
                        esMacro = esMacro[esSpeaker.Length..];
                    }

                    result.TryAdd(Normalize(enText), Evaluate(esMacro));
                    lines++;
                }
                catch (Exception ex)
                {
                    Fail(parts[0], ex);
                }
            }
        }

        Plain(result, false);
        log.Info($"MSQ: {lines} líneas en español listas para este personaje (armado n.º {builds} desde que cargó el plugin; "
            + (firstFailure is null ? "sin errores)" : $"{failures} con error, la primera: {firstFailure})"));
        return result;
    }

    private ReadOnlySeString Evaluate(string macro) => evaluator.EvaluateMacroString(FillUnset(macro), [], ClientLanguage.English);

    // "[gnum74==0]" → "[0==0]" when the game has not set gnum74: the same 0 the evaluator would read, without its error.
    private string FillUnset(string macro) => GlobalNumber.Replace(macro, m =>
        int.Parse(m.Groups[1].Value) - 1 is var i && (i >= globalCount || unset.Contains(i)) ? "0" : m.Value);

    private void Fail(string key, Exception ex)
    {
        failures++;
        firstFailure ??= $"{key}: {ex.Message}";
    }

    // Generic NPCs ("Carriage Driver") name the speaker from their own row, not from the line;
    // window labels (ui.ConfigKey.tsv, with windowLabels) are plain English too.
    private Dictionary<string, ReadOnlySeString> Plain(Dictionary<string, ReadOnlySeString> result, bool windowLabels)
    {
        var assembly = Assembly.GetExecutingAssembly();

        foreach (var resource in assembly.GetManifestResourceNames().Where(n => windowLabels ? n.StartsWith("ui.") : n == "npc.tsv"))
        {
            using var plain = new StreamReader(assembly.GetManifestResourceStream(resource)!);

            foreach (var line in plain.ReadToEnd().Split('\n').Skip(1))
            {
                if (line.TrimEnd('\r').Split('\t') is not [var en, var es])
                    continue;

                try
                {
                    result.TryAdd(Normalize(en), Evaluate(es));
                }
                catch (Exception ex)
                {
                    Fail(en, ex);
                }
            }
        }

        return result;
    }

    // "msq.0001-ManFst000_00083.tsv" → quest/000/ManFst000_00083; "msq.VoiceMan_03200.tsv" → cut_scene/032/VoiceMan_03200;
    // "msq.OpeningGridania.tsv" → opening/OpeningGridania; "msq.30111-Duty30111.tsv" → InstanceContentTextData;
    // "msq.03-FesHlx2026Guide_00977.tsv" → custom/009/FesHlx2026Guide_00977 (a quest id is always like FesHlx201_05467);
    // "msq.Aetheryte.tsv" → transport/Aetheryte (no "_" in the id).
    private static string SheetOf(string resource)
    {
        var id = IdOf(resource);
        return id.StartsWith("VoiceMan_") ? $"cut_scene/{id[^5..^2]}/{id}"
            : id.StartsWith("Opening") ? $"opening/{id}"
            : id.StartsWith("Duty") ? "InstanceContentTextData"
            : !id.Contains('_') ? $"transport/{id}"
            : Regex.IsMatch(id, @"^[A-Za-z]{6}\d{3}_\d{5}$") ? $"quest/{id[^5..^2]}/{id}"
            : $"custom/{id[^5..^2]}/{id}";
    }

    private static string IdOf(string resource)
    {
        var id = resource["msq.".Length..^".tsv".Length];
        return id[(id.IndexOf('-') + 1)..];
    }

    // "msq.30111-Duty30111.tsv" → TEXT_DUTY30111_
    private static string DutyPrefix(string resource) => $"TEXT_{IdOf(resource).ToUpperInvariant()}_";

    // The window may wrap or break lines differently from the sheet: compare words only.
    private nint Native(ReadOnlySeString spanish)
    {
        if (native.TryGetValue(spanish, out var pointer))
            return pointer;

        var bytes = spanish.Data.Span;
        pointer = System.Runtime.InteropServices.Marshal.AllocHGlobal(bytes.Length + 1);
        bytes.CopyTo(new Span<byte>((void*)pointer, bytes.Length));
        ((byte*)pointer)[bytes.Length] = 0;
        return native[spanish] = pointer;
    }

    private static string Normalize(string text) => string.Join(' ', text.Split(default(char[]), StringSplitOptions.RemoveEmptyEntries));

    private void Report(string message)
    {
        if (reported.Add(message))
            log.Info(message);
    }

    public void Dispose()
    {
        lifecycle.UnregisterListener(OnAddon, OnSubtitleDraw, OnArrayUpdate);
        chat.CheckMessageHandled -= OnChat;
        toasts.Toast -= OnToast;
        toasts.QuestToast -= OnQuestToast;
        toasts.ErrorToast -= OnErrorToast;
        clientState.Login -= Reset;
    }
}
