using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Timer = System.Windows.Forms.Timer;

namespace Zlink
{
    /// <summary>Tray menu in the app's glass style: rounded, translucent, fades in.</summary>
    sealed class GlassMenu : ContextMenuStrip
    {
        public static bool Dark = true;
        readonly Timer _fade = new Timer { Interval = 15 };
        static readonly string[] Glyphs = { "\uE8A7", "\uE73F", "\uE7E8" };

        public GlassMenu()
        {
            ShowImageMargin = false;
            DropShadowEnabled = true;
            Padding = new Padding(6);
            Font = new Font("Segoe UI", 10f);
            Renderer = new Look();
            _fade.Tick += delegate { Opacity = Math.Min(0.95, Opacity + 0.12); if (Opacity >= 0.95) _fade.Stop(); };
            Opening += delegate { Opacity = 0; BackColor = C("#131118", "#ffffff"); _fade.Start(); };
        }

        static Color C(string dark, string light) { return ColorTranslator.FromHtml(Dark ? dark : light); }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            int round = 2; // Windows 11 rounded corners, ignored on Windows 10
            try { DwmSetWindowAttribute(Handle, 33, ref round, 4); } catch { }
        }

        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int value, int size);

        sealed class Look : ToolStripRenderer
        {
            protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
            {
                var r = new Rectangle(Point.Empty, e.ToolStrip.Size);
                using (var b = new LinearGradientBrush(r, C("#1c1924", "#ffffff"), C("#131118", "#eeeeea"), 90f))
                    e.Graphics.FillRectangle(b, r);
                using (var rim = new Pen(C("#3d3650", "#d6d6d0")))
                    e.Graphics.DrawRectangle(rim, 0, 0, r.Width - 1, r.Height - 1);
            }

            protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
            {
                if (!e.Item.Selected) return;
                var g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                var r = new Rectangle(2, 1, e.Item.Width - 5, e.Item.Height - 3);
                using (var p = Round(r, 9))
                using (var fill = new SolidBrush(C("#2a2536", "#e4e4df")))
                using (var rim = new Pen(C("#4d4561", "#ffffff")))
                {
                    g.FillPath(fill, p);
                    g.DrawPath(rim, p);
                }
            }

            protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
            {
                int i = e.Item.Owner.Items.IndexOf(e.Item), h = e.Item.Height;
                if (i >= 0 && i < Glyphs.Length)
                    using (var f = new Font("Segoe MDL2 Assets", 10f))
                        TextRenderer.DrawText(e.Graphics, Glyphs[i], f, new Rectangle(8, 0, 24, h), C("#ff6a13", "#c94a00"),
                            TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter);
                TextRenderer.DrawText(e.Graphics, e.Text, e.TextFont, new Rectangle(38, 0, e.Item.Width - 40, h), C("#f1eef7", "#1a1b1e"),
                    TextFormatFlags.VerticalCenter | TextFormatFlags.Left);
            }

            static GraphicsPath Round(Rectangle r, int radius)
            {
                var p = new GraphicsPath();
                int d = radius * 2;
                p.AddArc(r.X, r.Y, d, d, 180, 90);
                p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
                p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
                p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
                p.CloseFigure();
                return p;
            }
        }

        protected override void OnItemAdded(ToolStripItemEventArgs e)
        {
            base.OnItemAdded(e);
            e.Item.AutoSize = false;
            float k = DeviceDpi / 96f;
            e.Item.Size = new Size((int)(220 * k), (int)(36 * k));
        }
    }
}
