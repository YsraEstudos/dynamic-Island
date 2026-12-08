using System.Drawing;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace SysGuard.Connect;

/// <summary>
/// Tema escuro das janelas do Connect. <see cref="Attach"/> pinta a janela e tudo que for adicionado a
/// ela depois, escurece a barra de título e troca, também quando o código muda a cor mais tarde, as
/// cores pensadas para fundo claro (texto preto, cinza, verde/vermelho/laranja escuros) por versões
/// legíveis no escuro. Assim o resto da UI continua usando as cores de sempre.
/// </summary>
internal static class DarkTheme
{
    public static readonly Color Window = Color.FromArgb(24, 24, 27);
    public static readonly Color Surface = Color.FromArgb(34, 34, 38);
    public static readonly Color Control = Color.FromArgb(48, 48, 54);
    public static readonly Color ControlHover = Color.FromArgb(62, 62, 70);
    public static readonly Color ControlPressed = Color.FromArgb(40, 72, 130);
    public static readonly Color Border = Color.FromArgb(72, 72, 80);
    public static readonly Color Text = Color.FromArgb(232, 232, 236);
    public static readonly Color Muted = Color.FromArgb(160, 160, 170);
    public static readonly Color Accent = Color.FromArgb(96, 156, 255);
    public static readonly Color Success = Color.FromArgb(110, 214, 140);
    public static readonly Color Error = Color.FromArgb(255, 120, 120);
    public static readonly Color Warning = Color.FromArgb(255, 186, 96);

    private static readonly ConditionalWeakTable<Control, object> Themed = new();

    /// <summary>Liga o tema na janela (chamar no construtor; vale para controles adicionados depois).</summary>
    public static void Attach(Form form)
    {
        ArgumentNullException.ThrowIfNull(form);
        form.HandleCreated += (_, _) => UseDarkTitleBar(form.Handle);
        if (form.IsHandleCreated) UseDarkTitleBar(form.Handle);
        ThemeTree(form);
    }

    /// <summary>Menu suspenso (não é filho da janela, então precisa de chamada própria).</summary>
    public static void Apply(ToolStrip strip)
    {
        ArgumentNullException.ThrowIfNull(strip);
        strip.Renderer = new ToolStripProfessionalRenderer(new DarkColorTable());
        strip.BackColor = Surface;
        strip.ForeColor = Text;
        foreach (ToolStripItem item in strip.Items) item.ForeColor = Text;
        strip.ItemAdded += (_, e) => { if (e.Item is not null) e.Item.ForeColor = Text; };
    }

    private static void ThemeTree(Control control)
    {
        ThemeControl(control);
        foreach (Control child in control.Controls) ThemeTree(child);
    }

    private static void ThemeControl(Control control)
    {
        if (Themed.TryGetValue(control, out _)) return;
        Themed.Add(control, new object());

        switch (control)
        {
            case Form form:
                form.BackColor = Window;
                form.ForeColor = Text;
                break;

            case Button button:
                button.FlatStyle = FlatStyle.Flat;
                button.UseVisualStyleBackColor = false;
                button.BackColor = Control;
                button.FlatAppearance.BorderColor = Border;
                button.FlatAppearance.MouseOverBackColor = ControlHover;
                button.FlatAppearance.MouseDownBackColor = ControlPressed;
                break;

            case TextBoxBase text:
                text.BackColor = Surface;
                text.BorderStyle = BorderStyle.FixedSingle;
                break;

            case ComboBox combo:
                combo.FlatStyle = FlatStyle.Flat;
                combo.BackColor = Control;
                break;

            case ListView list:
                ThemeListView(list);
                break;

            case LinkLabel link:
                link.LinkColor = Accent;
                link.ActiveLinkColor = Accent;
                link.VisitedLinkColor = Accent;
                break;
        }

        control.ForeColor = MapForeground(control.ForeColor);
        control.ForeColorChanged += (_, _) =>
        {
            var mapped = MapForeground(control.ForeColor);
            if (mapped.ToArgb() != control.ForeColor.ToArgb()) control.ForeColor = mapped;
        };
        if (control.ContextMenuStrip is { } menu) Apply(menu);
        control.ControlAdded += (_, e) => { if (e.Control is not null) ThemeTree(e.Control); };
    }

    private static void ThemeListView(ListView list)
    {
        list.BackColor = Surface;
        list.ForeColor = Text;
        list.OwnerDraw = true;
        list.DrawColumnHeader += (_, e) =>
        {
            using var background = new SolidBrush(Control);
            e.Graphics.FillRectangle(background, e.Bounds);
            using var line = new Pen(Border);
            e.Graphics.DrawLine(line, e.Bounds.Right - 1, e.Bounds.Top + 4, e.Bounds.Right - 1, e.Bounds.Bottom - 4);
            e.Graphics.DrawLine(line, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
            var textBounds = Rectangle.Inflate(e.Bounds, -6, 0);
            TextRenderer.DrawText(e.Graphics, e.Header?.Text ?? string.Empty, list.Font, textBounds, Text,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
        };
        list.DrawItem += (_, e) => e.DrawDefault = true;
        list.DrawSubItem += (_, e) => e.DrawDefault = true;
        list.HandleCreated += (_, _) => SetWindowTheme(list.Handle, "DarkMode_Explorer", null);
        if (list.IsHandleCreated) SetWindowTheme(list.Handle, "DarkMode_Explorer", null);
    }

    /// <summary>Troca cores de fundo claro pelas equivalentes do tema; o resto passa igual.</summary>
    internal static Color MapForeground(Color color)
    {
        int argb = color.ToArgb();
        if (argb == SystemColors.ControlText.ToArgb() || argb == SystemColors.WindowText.ToArgb()
            || argb == Color.Black.ToArgb())
            return Text;
        if (argb == SystemColors.GrayText.ToArgb() || argb == Color.Gray.ToArgb() || argb == Color.DimGray.ToArgb())
            return Muted;
        if (argb == Color.Firebrick.ToArgb() || argb == Color.DarkRed.ToArgb() || argb == Color.Red.ToArgb())
            return Error;
        if (argb == Color.DarkGreen.ToArgb() || argb == Color.Green.ToArgb() || argb == Color.ForestGreen.ToArgb())
            return Success;
        if (argb == Color.DarkOrange.ToArgb() || argb == Color.Orange.ToArgb() || argb == Color.DarkGoldenrod.ToArgb())
            return Warning;
        return color;
    }

    private static void UseDarkTitleBar(IntPtr handle)
    {
        if (handle == IntPtr.Zero) return;
        try
        {
            int on = 1;
            // 20 = DWMWA_USE_IMMERSIVE_DARK_MODE (Windows 10 20H1+); 19 nas builds anteriores.
            if (DwmSetWindowAttribute(handle, 20, ref on, sizeof(int)) != 0)
                DwmSetWindowAttribute(handle, 19, ref on, sizeof(int));
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // Sem DWM: só a barra de título fica clara.
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    private static extern int SetWindowTheme(IntPtr hwnd, string? subAppName, string? subIdList);

    private sealed class DarkColorTable : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => Surface;
        public override Color MenuBorder => Border;
        public override Color MenuItemBorder => Border;
        public override Color MenuItemSelected => ControlHover;
        public override Color MenuItemSelectedGradientBegin => ControlHover;
        public override Color MenuItemSelectedGradientEnd => ControlHover;
        public override Color MenuItemPressedGradientBegin => Control;
        public override Color MenuItemPressedGradientEnd => Control;
        public override Color ImageMarginGradientBegin => Surface;
        public override Color ImageMarginGradientMiddle => Surface;
        public override Color ImageMarginGradientEnd => Surface;
        public override Color SeparatorDark => Border;
        public override Color SeparatorLight => Border;
    }
}
