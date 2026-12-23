using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Textures;
using GatheringLogHelper.Services;

namespace GatheringLogHelper.UI;

internal sealed partial class MainWindow
{
    private static Vector4 Rgb(int rgb) => new((rgb >> 16) / 255f, ((rgb >> 8) & 255) / 255f, (rgb & 255) / 255f, 1);
    private int pair;
    private static readonly (string Name, int Mining, int Botany)[] Pairs =
    [
        ("铜与苔",0xe29a5e,0x97c06c), ("银与青",0xb9c6d6,0x63b9a6),
        ("金与藤",0xe0bd5a,0xa99ae2), ("朱与蓝",0xea8467,0x6fa6dc)
    ];
    private Vector4 Text => Rgb(0xece9df);
    private Vector4 Muted => Rgb(0xc3c7be);
    private Vector4 Dim => Rgb(0xa8afa5);
    private Vector4 Bg => Rgb(0x181c1a);
    private Vector4 Panel => Rgb(0x0f1211);
    private Vector4 Card => Rgb(0x1e2320);
    private Vector4 Hover => Rgb(0x262c28);
    private Vector4 Border => Rgb(0x2a302c);
    private Vector4 Warn => Rgb(0xe8cf6a);
    private Vector4 Bad => Rgb(0xf07a6c);
    private Vector4 Accent => DisplayRoute?.Node.Job==GatheringJob.Miner ? LeftColor : RightColor;
    private Vector4 LeftColor => Rgb(Pairs[pair].Mining);
    private Vector4 RightColor => Rgb(Pairs[pair].Botany);
    private Vector4 JobColor(GatheringJob job) => job==GatheringJob.Miner ? LeftColor : RightColor;
    private Vector4 Tint => Vector4.Lerp(Bg, Accent, .17f);
    private static float U => ImGui.GetFontSize() / 17f;
    private static uint Col(Vector4 color) => ImGui.GetColorU32(color);
    private static ImDrawListPtr DrawList => ImGui.GetWindowDrawList();
    private static string Clock(int minute) => $"{minute / 60 % 24:00}:{minute % 60:00}";
    private static string JobName(GatheringJob job) => job == GatheringJob.Miner ? "采矿工" : "园艺工";
    private static Vector2 V(float x, float y) => new Vector2(x, y) * U;

    private readonly struct Palette : IDisposable
    {
        private readonly int count;
        public Palette(MainWindow ui)
        {
            int n = 0;
            void Push(ImGuiCol slot, Vector4 c) { ImGui.PushStyleColor(slot, c); n++; }
            var (Text,Dim,Bg,Card,Border,Hover,Panel,Muted)=(ui.Text,ui.Dim,ui.Bg,ui.Card,ui.Border,ui.Hover,ui.Panel,ui.Muted);
            Push(ImGuiCol.Text, Text); Push(ImGuiCol.TextDisabled, Dim);
            Push(ImGuiCol.WindowBg, Bg); Push(ImGuiCol.PopupBg, Card); Push(ImGuiCol.ChildBg, Bg);
            Push(ImGuiCol.Border, Border); Push(ImGuiCol.Separator, Border);
            Push(ImGuiCol.Button, Hover); Push(ImGuiCol.ButtonHovered, Rgb(0x333333));
            Push(ImGuiCol.ButtonActive, ui.Tint); Push(ImGuiCol.FrameBg, Panel);
            Push(ImGuiCol.FrameBgHovered, Hover); Push(ImGuiCol.FrameBgActive, Hover);
            Push(ImGuiCol.Header, ui.Tint); Push(ImGuiCol.HeaderHovered, Hover);
            Push(ImGuiCol.HeaderActive, ui.Tint); Push(ImGuiCol.CheckMark, ui.Accent);
            Push(ImGuiCol.SliderGrab, ui.Accent); Push(ImGuiCol.SliderGrabActive, ui.LeftColor);
            Push(ImGuiCol.PlotHistogram, ui.Accent); Push(ImGuiCol.ScrollbarBg, Bg);
            Push(ImGuiCol.ScrollbarGrab, Rgb(0x404040)); Push(ImGuiCol.ScrollbarGrabActive, Dim);
            Push(ImGuiCol.ScrollbarGrabHovered, Muted); Push(ImGuiCol.TableHeaderBg, Card);
            Push(ImGuiCol.TableBorderStrong, Border); Push(ImGuiCol.TableBorderLight, Hover);
            Push(ImGuiCol.TableRowBgAlt, Card); Push(ImGuiCol.TextSelectedBg, ui.Tint);
            Push(ImGuiCol.ResizeGrip, Border); Push(ImGuiCol.ResizeGripHovered, ui.Accent);
            Push(ImGuiCol.ResizeGripActive, ui.Accent); Push(ImGuiCol.TitleBg, Panel);
            Push(ImGuiCol.TitleBgActive, Panel); Push(ImGuiCol.TitleBgCollapsed, Panel);
            count = n;
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, V(10, 9));
            ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, V(9, 6));
            ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, V(8, 6));
            ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 5 * U);
            ImGui.PushStyleVar(ImGuiStyleVar.ChildRounding, 7 * U);
            ImGui.PushStyleVar(ImGuiStyleVar.ScrollbarSize, 9 * U);
            ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, 5 * U);
            ImGui.PushStyleVar(ImGuiStyleVar.PopupRounding, 6 * U);
            ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 1f);
        }
        public void Dispose() { ImGui.PopStyleVar(9); ImGui.PopStyleColor(count); }
    }

    // Reuse the atlas at its native UI size for body text. Resampling dense Chinese
    // glyphs at 13/17 or 15/17 made strokes disappear. Measure at the same scale as draw.
    private static float TextPixels(float size) => size <= 19 ? ImGui.GetFontSize() : MathF.Round(size * U);
    private static Vector2 Snap(Vector2 point) => new(MathF.Round(point.X), MathF.Round(point.Y));
    private static float Measure(string s, float size = 17) =>
        ImGui.CalcTextSize(s).X * TextPixels(size) / ImGui.GetFontSize();
    private static string Fit(string s, float width, float size)
    {
        if (Measure(s, size) <= width) return s;
        var left = 0; var right = s.Length;
        float room = width - Measure("…", size);
        if (room <= 0) return "";
        while (left < right)
        {
            int mid = (left + right + 1) / 2;
            if (Measure(s[..mid], size) > room) right = mid - 1;
            else left = mid;
        }
        if (left > 0 && char.IsHighSurrogate(s[left-1])) --left;
        return s[..left] + "…";
    }
    private static void Label(Vector2 pos, string s, Vector4 color, float size = 17, float width = float.MaxValue)
    {
        if (string.IsNullOrEmpty(s) || width <= 0) return;
        var pixels = TextPixels(size);
        pos.Y += (size * U - pixels) * .5f;
        DrawList.AddText(ImGui.GetFont(), pixels, Snap(pos), Col(color),
            width == float.MaxValue ? s : Fit(s.ReplaceLineEndings(" "), width, size), 0);
    }
    private static void EndLabel(Vector2 pos, string s, Vector4 color, float size = 17)
        => Label(pos - new Vector2(Measure(s, size), 0), s, color, size);
    private static void Middle(Vector2 pos, string s, Vector4 color, float size)
        => Label(pos - new Vector2(Measure(s, size) * .5f, size * U * .5f), s, color, size);

    private void Glyph(Vector2 center, FontAwesomeIcon icon, Vector4 color, float size=16)
    {
        var font = host == null ? ImGui.GetFont() : host.UiBuilder.FontIcon;
        string text = char.ConvertFromUtf32((int)icon);
        var pixels = MathF.Round(size * U);
        var width = font.GetCharAdvance((ushort)icon) * pixels / Math.Max(1, font.FontSize);
        DrawList.AddText(font, pixels, Snap(center - new Vector2(width, pixels) * .5f), Col(color), text, 0);
    }
    private void Icon(FontAwesomeIcon icon, Vector4 color)
    {
        var pos = ImGui.GetCursorScreenPos();
        ImGui.Dummy(V(18,17));
        Glyph(pos + V(9,8.5f), icon, color);
    }
    private void ItemAt(Vector2 pos, GatheringEntry item, float size)
    {
        if (!ImGui.IsRectVisible(pos, pos + new Vector2(size))) return;
        if (textures != null && item.IconId > 0 &&
            textures.TryGetFromGameIcon(new GameIconLookup(item.IconId), out var shared) &&
            shared.TryGetWrap(out var wrap, out _))
        {
            DrawList.AddImageRounded(wrap.Handle, pos, pos + new Vector2(size), Vector2.Zero, Vector2.One,
                Col(Vector4.One), size * .14f);
            return;
        }
        DrawList.AddRectFilled(pos, pos + new Vector2(size), Col(Vector4.Lerp(Bg,JobColor(item.Job),.16f)), size * .15f);
        Glyph(pos + new Vector2(size * .5f), item.Sublime ? FontAwesomeIcon.Star :
            item.Job == GatheringJob.Botanist ? FontAwesomeIcon.Leaf : FontAwesomeIcon.Gem, JobColor(item.Job), size * .57f/U);
    }
    private void ItemIcon(GatheringEntry e, float size)
    {
        var at = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(size));
        ItemAt(at, e, size);
    }
    private static void Tip(string text)
    {
        if (!ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) return;
        ImGui.BeginTooltip();
        ImGui.PushTextWrapPos(560 * U);
        try { ImGui.TextUnformatted(text); }
        finally { ImGui.PopTextWrapPos(); ImGui.EndTooltip(); }
    }

    private void Rule(Vector2 pos, float width, float height, bool fade=false)
    {
        if (width <= 0 || height <= 0) return;
        DrawList.AddRectFilled(pos,pos+new Vector2(width,height),Col(fade?Border:Accent));
    }
    private void Gauge(Vector2 pos, float ratio, float width, float height, bool gray=false)
    {
        ratio = Math.Clamp(ratio, 0, 1);
        DrawList.AddRectFilled(pos, pos + new Vector2(width,height), Col(Border), height * .5f);
        if (ratio <= 0) return;
        DrawList.AddRectFilled(pos, pos + new Vector2(width*ratio,height), Col(gray?Muted:Accent),height*.5f);
    }
    private void Bar(float ratio, float width, float height)
    {
        var pos = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width,height));
        Gauge(pos, ratio, width, height);
    }
    private void Header(string title)
    {
        var pos = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(Measure(title,21), 36*U));
        Label(pos+V(0,6),title,Text,21);
    }
    private static bool Select(string label, ref int index, string[] choices, float width)
    {
        if (choices.Length == 0) return false;
        index = Math.Clamp(index,0,choices.Length-1);
        ImGui.SetNextItemWidth(width);
        if (!ImGui.BeginCombo(label, choices[index])) return false;
        bool changed=false;
        try
        {
            for (int i=0;i<choices.Length;i++)
            {
                if (ImGui.Selectable(choices[i], i==index)) {index=i;changed=true;}
                if (i==index) ImGui.SetItemDefaultFocus();
            }
        }
        finally {ImGui.EndCombo();}
        return changed;
    }
    private bool Button(string label, bool primary=false, float width=0)
    {
        if (!primary) return ImGui.Button(label, new Vector2(width,0));
        var visible=label.Split("##",2)[0];
        var size=new Vector2(width>0?width:Measure(visible)+26*U, ImGui.GetFrameHeight());
        var pos=ImGui.GetCursorScreenPos();
        bool pressed=ImGui.InvisibleButton(label,size);
        PaintPrimary(pos,size,ImGui.IsItemHovered());
        Middle(pos+size/2,visible,Panel,16);
        return pressed;
    }
    private void PaintPrimary(Vector2 pos, Vector2 size, bool hovered)
    {
        DrawList.AddRectFilled(pos,pos+size,Col(hovered?Vector4.One:Text),4*U);
    }
    private bool IconButton(string id, FontAwesomeIcon icon, string tip, float size=28, Vector4? ink=null, float rotation=0)
    {
        Vector2 at=ImGui.GetCursorScreenPos(), box=V(size,size);
        bool hit=ImGui.InvisibleButton(id,box);
        bool hot=ImGui.IsItemHovered();
        if(hot) DrawList.AddRectFilled(at,at+box,Col(Hover),5*U);
        int first = rotation == 0 ? 0 : DrawList.VtxBuffer.Size;
        Glyph(at+box*.5f,icon,hot?Text:ink??Muted,15);
        if (rotation != 0)
        {
            // Rotate around the rendered glyph's center, including font offsets and pixel snapping.
            var quad = DrawList.VtxBuffer.AsSpan()[first..];
            if (quad.Length == 4)
            {
                var transform = Matrix3x2.CreateRotation(rotation, (quad[0].Pos + quad[2].Pos) * .5f);
                foreach (ref var vertex in quad) vertex.Pos = Vector2.Transform(vertex.Pos, transform);
            }
        }
        Tip(tip);
        return hit;
    }
}
