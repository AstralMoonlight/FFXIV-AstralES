using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.GameFonts;
using Dalamud.Interface.ManagedFontAtlas;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;

namespace AstralES;

/// <summary>
/// /astrales: one switch per kind of text, so a player can keep, say, the quests and the action
/// tooltips in Spanish and the windows in English. The switches change a draft; "Aplicar" saves it
/// and refreshes what is on screen.
/// <para>
/// Graphite panels and one lime accent that means "on"; each switch is a full-width row with the
/// state written at its right, in the game's own condensed face (nothing is shipped).
/// </para>
/// </summary>
public sealed class ConfigWindow : Window, IDisposable
{
    private static readonly Vector4 Bg = Hex(0x1C1C1A, 0.97f);
    private static readonly Vector4 Panel = Hex(0x232220);
    private static readonly Vector4 Surface = Hex(0x2B2A27);
    private static readonly Vector4 SurfaceHover = Hex(0x34332F);
    private static readonly Vector4 Line = Hex(0x3A3936);
    private static readonly Vector4 Text = Hex(0xEDE8DF);
    private static readonly Vector4 TextDim = Hex(0xB5AFA4);
    private static readonly Vector4 Muted = Hex(0x8A857C);
    private static readonly Vector4 Accent = Hex(0xB6FF5C);
    private static readonly Vector4 OnAccent = Hex(0x16240A);
    private const float Rounding = 4f;

    private readonly Config config;
    private readonly Action apply;
    private readonly IFontHandle label;
    private Config draft;
    private IDisposable? colours;
    private IDisposable? styles;

    public ConfigWindow(Config config, IDalamudPluginInterface pluginInterface, Action apply)
        : base("AstralES###astrales-config")
    {
        this.config = config;
        this.apply = apply;
        draft = config.Clone();
        label = pluginInterface.UiBuilder.FontAtlas.NewGameFontHandle(new GameFontStyle(GameFontFamilyAndSize.TrumpGothic184));

        Size = new Vector2(440, 700);
        SizeCondition = ImGuiCond.FirstUseEver;
    }

    // Changes left without "Aplicar" are dropped when the window closes.
    public override void OnOpen() => draft = config.Clone();

    public override void Draw()
    {
        Switch("Traducción al español", ref draft.Enabled);
        Hint("Apagado, todo queda en inglés sin tocar lo que elegiste abajo.");

        using (ImRaii.Disabled(!draft.Enabled))
        {
            Heading("Combate");
            Switch("Habilidades y rasgos", ref draft.Actions);
            Hint("El tooltip de cada acción y rasgo.");
            Switch("Estados", ref draft.Statuses);
            Hint("Buffs y debuffs al pasar el mouse.");

            Heading("Historia");
            Switch("Misiones e historia", ref draft.Story);
            Hint("Diálogos, cinemáticas, Journal, Duty List, frases de combate y eventos.");

            Heading("Interfaz");
            Switch("Ventanas y menús", ref draft.Interface);
            Hint("Títulos, botones, opciones, System Configuration y las ayudas del menú principal.");
            Switch("Mensajes del sistema", ref draft.System);
            Hint("Los avisos del chat y los que salen en el centro de la pantalla.");
        }

        ImGui.Spacing();
        ImGui.Spacing();
        var pending = !draft.SameChoices(config);

        if (ApplyButton(pending))
        {
            config.CopyChoices(draft);
            apply();
        }

        Hint(pending
            ? "Hay cambios sin aplicar."
            : "Al aplicar cambian las ventanas abiertas; los diálogos y menús de NPC, al volver a abrirlos. Si algo sigue en el idioma anterior, reinicia el juego.");

        Heading("Avanzado");
        Switch("Diagnóstico en /xllog", ref config.Diagnostics);
        Hint("Anota cada texto que llega, para reportar lo que sale en inglés. Se activa al instante y no se guarda.");
    }

    /// <summary>Palette and spacing around this window only, so Dalamud's own windows keep theirs.</summary>
    public override void PreDraw()
    {
        colours = ImRaii.PushColor(ImGuiCol.WindowBg, Bg)
            .Push(ImGuiCol.Border, Line)
            .Push(ImGuiCol.Text, Text)
            .Push(ImGuiCol.TextDisabled, Muted)
            .Push(ImGuiCol.TitleBg, Bg)
            .Push(ImGuiCol.TitleBgActive, Panel)
            .Push(ImGuiCol.TitleBgCollapsed, Bg)
            .Push(ImGuiCol.ScrollbarBg, Vector4.Zero)
            .Push(ImGuiCol.ScrollbarGrab, Line)
            .Push(ImGuiCol.ScrollbarGrabHovered, Muted)
            .Push(ImGuiCol.ScrollbarGrabActive, Accent)
            .Push(ImGuiCol.ResizeGrip, Vector4.Zero)
            .Push(ImGuiCol.ResizeGripHovered, Line)
            .Push(ImGuiCol.ResizeGripActive, Accent);

        styles = ImRaii.PushStyle(ImGuiStyleVar.WindowRounding, 6f)
            .Push(ImGuiStyleVar.WindowBorderSize, 1f)
            .Push(ImGuiStyleVar.WindowPadding, new Vector2(12, 12))
            .Push(ImGuiStyleVar.ItemSpacing, new Vector2(8, 6))
            .Push(ImGuiStyleVar.ScrollbarSize, 10f);
    }

    public override void PostDraw()
    {
        styles?.Dispose();
        colours?.Dispose();
    }

    /// <summary>
    /// The whole row is the button: a lime bar down its left edge and SÍ / NO at its right while
    /// it is on, so the state reads at a glance and the target is the full width.
    /// </summary>
    private void Switch(string text, ref bool value)
    {
        var width = Math.Max(ImGui.GetContentRegionAvail().X, 1f);
        var height = ImGui.GetFrameHeight() + 8;
        var min = ImGui.GetCursorScreenPos();
        var max = min + new Vector2(width, height);

        if (ImGui.InvisibleButton($"##{text}", new Vector2(width, height)))
            value = !value;

        var draw = ImGui.GetWindowDrawList();
        var fill = ImGui.IsItemHovered() ? SurfaceHover : value ? Surface : Panel;

        draw.AddRectFilled(min, max, U(fill), Rounding);
        draw.AddRectFilled(min, min + new Vector2(4, height), U(value ? Accent : Line), Rounding, ImDrawFlags.RoundCornersLeft);

        using (Font())
        {
            var y = min.Y + ((height - ImGui.GetTextLineHeight()) / 2);
            var state = value ? "SÍ" : "NO";

            draw.AddText(new Vector2(min.X + 14, y), U(value ? Text : TextDim), text);
            draw.AddText(new Vector2(max.X - ImGui.CalcTextSize(state).X - 12, y), U(value ? Accent : Muted), state);
        }
    }

    /// <summary>
    /// Solid lime while there is something to apply, a flat dimmed bar when not. It still works
    /// then: applying again refreshes the open windows with the current choices.
    /// </summary>
    private bool ApplyButton(bool pending)
    {
        var width = Math.Max(ImGui.GetContentRegionAvail().X, 1f);
        var height = ImGui.GetFrameHeight() + 12;
        var min = ImGui.GetCursorScreenPos();
        var max = min + new Vector2(width, height);

        var pressed = ImGui.InvisibleButton("##aplicar", new Vector2(width, height));
        var hovered = ImGui.IsItemHovered();
        var fill = pending ? hovered ? Vector4.Lerp(Accent, Text, 0.25f) : Accent : hovered ? SurfaceHover : Panel;
        var draw = ImGui.GetWindowDrawList();

        draw.AddRectFilled(min, max, U(fill), Rounding);

        using (Font())
        {
            var size = ImGui.CalcTextSize("APLICAR");
            draw.AddText(min + ((max - min - size) / 2), U(pending ? OnAccent : Muted), "APLICAR");
        }

        return pressed;
    }

    /// <summary>A lime tick, the title in capitals and a hairline to the edge: what separates the groups.</summary>
    private void Heading(string title)
    {
        ImGui.Spacing();
        ImGui.Spacing();

        using (Font())
        {
            var draw = ImGui.GetWindowDrawList();
            var start = ImGui.GetCursorScreenPos();
            var height = ImGui.GetTextLineHeight();

            draw.AddRectFilled(start + new Vector2(0, 3), start + new Vector2(3, height - 3), U(Accent));
            ImGui.SetCursorScreenPos(start + new Vector2(10, 0));

            using (ImRaii.PushColor(ImGuiCol.Text, TextDim))
                ImGui.TextUnformatted(title.ToUpperInvariant());

            ImGui.SameLine();
            var from = ImGui.GetCursorScreenPos().X;
            var y = start.Y + (height / 2);

            draw.AddLine(new Vector2(from, y), new Vector2(from + ImGui.GetContentRegionAvail().X, y), U(Line));
            ImGui.NewLine();
        }
    }

    private static void Hint(string text)
    {
        using (ImRaii.PushColor(ImGuiCol.Text, Muted))
            ImGui.TextWrapped(text);
    }

    // Falls back to the default font while the game font loads.
    private IDisposable? Font() => label.Available ? label.Push() : null;

    // Through ImGui rather than packed by hand, so the disabled block greys these too.
    private static uint U(Vector4 colour) => ImGui.GetColorU32(colour);

    private static Vector4 Hex(uint rgb, float alpha = 1f) =>
        new(((rgb >> 16) & 0xFF) / 255f, ((rgb >> 8) & 0xFF) / 255f, (rgb & 0xFF) / 255f, alpha);

    public void Dispose() => label.Dispose();
}
