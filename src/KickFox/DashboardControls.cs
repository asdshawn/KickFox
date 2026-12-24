using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace KickFox
{
    public class DoubleBufferedListView : ListView
    {
        public DoubleBufferedListView()
        {
            DoubleBuffered = true;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);
        }
    }

    public class TopologyBarControl : Control
    {
        private StatusSnapshot status;

        public TopologyBarControl()
        {
            DoubleBuffered = true;
            SetStyle(ControlStyles.ResizeRedraw | ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
            BackColor = Color.FromArgb(248, 250, 252);
            Font = SystemFonts.MessageBoxFont;
        }

        public void SetStatus(StatusSnapshot snapshot)
        {
            status = snapshot;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

            Rectangle card = new Rectangle(0, 0, Width - 1, Height - 1);
            using (var bg = new SolidBrush(Color.White))
            using (var border = new Pen(Color.FromArgb(203, 213, 225), 1f))
            {
                FillRoundRect(g, bg, card, 8);
                DrawRoundRect(g, border, card, 8);
            }

            bool hasService = status != null;
            MonitorState ms = hasService ? status.GetState() : MonitorState.Disabled;
            bool paused = !hasService || ms == MonitorState.Disabled || ms == MonitorState.PausedTemp;
            bool isWired = hasService && status.Band == "Ethernet";

            Color colorGray = Color.FromArgb(148, 163, 184);
            Color colorGreen = Color.FromArgb(22, 163, 74);
            Color colorAmber = Color.FromArgb(217, 119, 6);
            Color colorRed = Color.FromArgb(220, 38, 38);
            Color colorBlue = Color.FromArgb(2, 132, 199);

            Color link1Color = colorGray;
            string link1Top = "--";
            string link1Bottom = "";
            if (hasService && !paused)
            {
                if (ms == MonitorState.Kicking || ms == MonitorState.Sleeping || (!status.GatewayReachable && ms != MonitorState.Starting && ms != MonitorState.Checking && ms != MonitorState.ResumeGrace))
                {
                    link1Color = colorRed;
                }
                else if (isWired)
                {
                    link1Color = colorGreen;
                }
                else if (status.RssiDbm < 0 && status.RssiDbm <= -72)
                {
                    link1Color = colorAmber;
                }
                else if (ms == MonitorState.Starting || ms == MonitorState.Checking || ms == MonitorState.ResumeGrace)
                {
                    link1Color = colorBlue;
                }
                else
                {
                    link1Color = colorGreen;
                }

                if (isWired)
                {
                    link1Top = L10n.T("Ethernet", "有線網路");
                    link1Bottom = status.GatewayPingMs >= 0 ? string.Format("{0} ms", status.GatewayPingMs) : "--";
                }
                else if (!string.IsNullOrEmpty(status.Ssid))
                {
                    string chText = status.Channel > 0 ? string.Format(" Ch{0}", status.Channel) : "";
                    link1Top = string.Format("{0} · {1}{2}", status.Ssid, string.IsNullOrEmpty(status.Band) ? "Wi-Fi" : status.Band, chText);
                    string rssiText = status.RssiDbm < 0 ? string.Format("{0} dBm", status.RssiDbm) : "--";
                    string gwText = status.GatewayPingMs >= 0 ? string.Format("{0} ms", status.GatewayPingMs) : L10n.T("no reply", "無回應");
                    string rateText = status.RxMbps > 0 ? string.Format("{0:0} Mbps · ", status.RxMbps) : "";
                    link1Bottom = string.Format("{0} · {1}{2}", rssiText, rateText, gwText);
                }
                else
                {
                    link1Top = L10n.T("Wi-Fi disconnected", "Wi-Fi 未連線");
                    link1Bottom = L10n.T("no link", "無連線");
                }
            }

            Color link2Color = colorGray;
            string link2Top = "--";
            string link2Bottom = "";
            if (hasService && !paused)
            {
                if (ms == MonitorState.CaptivePortal)
                {
                    link2Color = colorBlue;
                    link2Top = L10n.T("Login required", "需要網頁登入");
                    link2Bottom = L10n.T("Captive Portal", "驗證頁面");
                }
                else if (ms == MonitorState.UpstreamWifi || ms == MonitorState.UpstreamWired || ms == MonitorState.Kicking || ms == MonitorState.Sleeping)
                {
                    link2Color = colorRed;
                    link2Top = L10n.T("Unreachable", "無法連線");
                    link2Bottom = L10n.T("Loss 100%", "掉包 100%");
                }
                else if (ms == MonitorState.Degraded || (status.LossPct >= 20 && status.LossPct < 100))
                {
                    link2Color = colorAmber;
                    link2Top = status.ExternalPingMs >= 0 ? string.Format("{0} ms", status.ExternalPingMs) : "--";
                    link2Bottom = string.Format(L10n.T("Loss {0}% · Jitter {1} ms", "掉包 {0}% · 抖動 {1} ms"), status.LossPct, status.JitterMs);
                }
                else if (status.ExternalPingMs >= 0)
                {
                    link2Color = colorGreen;
                    link2Top = string.Format("{0} ms", status.ExternalPingMs);
                    link2Bottom = string.Format(L10n.T("Jitter {0} ms · Loss {1}%", "抖動 {0} ms · 掉包 {1}%"), status.JitterMs, status.LossPct);
                }
                else
                {
                    link2Color = colorBlue;
                    link2Top = L10n.T("Probing...", "探測中...");
                }
            }

            Color dnsColor = colorGray;
            string dnsText = "DNS: --";
            if (hasService && !paused)
            {
                if (status.ExternalPingMs < 0)
                {
                    dnsColor = colorGray;
                    dnsText = "DNS: --";
                }
                else if (!status.DnsHealthy || status.DnsMs < 0)
                {
                    dnsColor = colorRed;
                    dnsText = L10n.T("DNS: timeout", "DNS：逾時");
                }
                else if (status.DnsMs > 120)
                {
                    dnsColor = colorAmber;
                    dnsText = string.Format("DNS: {0} ms", status.DnsMs);
                }
                else
                {
                    dnsColor = colorGreen;
                    dnsText = string.Format("DNS: {0} ms", status.DnsMs);
                }
            }

            // Layout nodes horizontally
            int padX = Math.Max(14, (int)(Width * 0.02));
            int dnsW = Math.Max(92, (int)(Width * 0.13));
            int usableW = Math.Max(200, Width - padX * 2 - dnsW - 14);
            int nodeW = Math.Max(90, Math.Min(138, usableW / 5));
            int nodeH = Math.Max(42, Height - 28);
            int cy = Height / 2;
            int nodeY = cy - nodeH / 2;

            Rectangle pcRect = new Rectangle(padX, nodeY, nodeW, nodeH);
            Rectangle rtrRect = new Rectangle(padX + (usableW - nodeW) / 2, nodeY, nodeW, nodeH);
            Rectangle netRect = new Rectangle(padX + usableW - nodeW, nodeY, nodeW, nodeH);
            Rectangle dnsRect = new Rectangle(Width - padX - dnsW, cy - 17, dnsW, 34);

            DrawLink(g, pcRect.Right + 4, rtrRect.Left - 4, cy, link1Color, link1Top, link1Bottom);
            DrawLink(g, rtrRect.Right + 4, netRect.Left - 4, cy, link2Color, link2Top, link2Bottom);

            DrawNode(g, pcRect, L10n.T("This PC", "本機 PC"), isWired ? "Ethernet" : (hasService && !string.IsNullOrEmpty(status.PhyType) ? status.PhyType : "Wi-Fi"), hasService ? colorGreen : colorGray);
            DrawNode(g, rtrRect, L10n.T("Router", "路由器"), (hasService && !string.IsNullOrEmpty(status.GatewayIp)) ? status.GatewayIp : "--", link1Color);
            DrawNode(g, netRect, L10n.T("Internet", "網際網路"), (hasService && status.ExternalPingMs >= 0) ? L10n.T("Reachable", "暢通") : (paused ? L10n.T("Paused", "暫停") : L10n.T("Down", "中斷")), link2Color);

            // DNS pill badge
            using (var bg = new SolidBrush(Color.FromArgb(241, 245, 249)))
            using (var pen = new Pen(dnsColor, 1.4f))
            using (var dot = new SolidBrush(dnsColor))
            using (var tb = new SolidBrush(Color.FromArgb(30, 41, 59)))
            using (var f = new Font(Font.FontFamily, 8.5f, FontStyle.Bold))
            {
                FillRoundRect(g, bg, dnsRect, 6);
                DrawRoundRect(g, pen, dnsRect, 6);
                g.FillEllipse(dot, dnsRect.X + 8, dnsRect.Y + (dnsRect.Height - 8) / 2, 8, 8);
                Rectangle txtRect = new Rectangle(dnsRect.X + 20, dnsRect.Y, dnsRect.Width - 24, dnsRect.Height);
                var sf = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter };
                g.DrawString(dnsText, f, tb, txtRect, sf);
            }
        }

        private void DrawNode(Graphics g, Rectangle rect, string title, string subtitle, Color accent)
        {
            using (var bg = new SolidBrush(Color.FromArgb(248, 250, 252)))
            using (var pen = new Pen(Color.FromArgb(203, 213, 225), 1f))
            using (var dot = new SolidBrush(accent))
            using (var tb = new SolidBrush(Color.FromArgb(15, 23, 42)))
            using (var sb = new SolidBrush(Color.FromArgb(100, 116, 139)))
            using (var tf = new Font(Font.FontFamily, 9f, FontStyle.Bold))
            using (var subf = new Font(Font.FontFamily, 7.8f, FontStyle.Regular))
            {
                FillRoundRect(g, bg, rect, 6);
                DrawRoundRect(g, pen, rect, 6);
                g.FillEllipse(dot, rect.X + 8, rect.Y + 10, 8, 8);
                var sf = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Near, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
                g.DrawString(title, tf, tb, new RectangleF(rect.X + 20, rect.Y + 6, rect.Width - 26, 18), sf);
                g.DrawString(subtitle, subf, sb, new RectangleF(rect.X + 8, rect.Y + 25, rect.Width - 14, 16), sf);
            }
        }

        private void DrawLink(Graphics g, int x1, int x2, int cy, Color color, string topText, string bottomText)
        {
            if (x2 <= x1 + 8) return;
            using (var p = new Pen(color, 2.2f))
            {
                p.EndCap = LineCap.ArrowAnchor;
                g.DrawLine(p, x1, cy, x2, cy);
            }
            using (var topBrush = new SolidBrush(Color.FromArgb(30, 41, 59)))
            using (var botBrush = new SolidBrush(color))
            using (var topFont = new Font(Font.FontFamily, 7.8f, FontStyle.Bold))
            using (var botFont = new Font(Font.FontFamily, 7.4f, FontStyle.Regular))
            {
                var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
                g.DrawString(topText, topFont, topBrush, new RectangleF(x1, cy - 22, x2 - x1, 18), sf);
                g.DrawString(bottomText, botFont, botBrush, new RectangleF(x1, cy + 5, x2 - x1, 16), sf);
            }
        }

        internal static void FillRoundRect(Graphics g, Brush b, Rectangle r, int radius)
        {
            using (GraphicsPath path = CreateRoundRect(r, radius)) g.FillPath(b, path);
        }

        internal static void DrawRoundRect(Graphics g, Pen p, Rectangle r, int radius)
        {
            using (GraphicsPath path = CreateRoundRect(r, radius)) g.DrawPath(p, path);
        }

        private static GraphicsPath CreateRoundRect(Rectangle r, int radius)
        {
            int d = radius * 2;
            var path = new GraphicsPath();
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }

    public class MetricCardControl : Control
    {
        private string title = "";
        private string valueText = "--";
        private string subText = "";
        private Color accentColor = Color.FromArgb(37, 99, 235);

        public MetricCardControl()
        {
            DoubleBuffered = true;
            SetStyle(ControlStyles.ResizeRedraw | ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
            BackColor = Color.FromArgb(248, 250, 252);
            Font = SystemFonts.MessageBoxFont;
        }

        public void SetData(string title, string valueText, string subText, Color accentColor)
        {
            this.title = title ?? "";
            this.valueText = valueText ?? "--";
            this.subText = subText ?? "";
            this.accentColor = accentColor;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

            Rectangle card = new Rectangle(0, 0, Width - 1, Height - 1);
            using (var bg = new SolidBrush(Color.White))
            using (var border = new Pen(Color.FromArgb(226, 232, 240), 1f))
            using (var accent = new SolidBrush(accentColor))
            {
                TopologyBarControl.FillRoundRect(g, bg, card, 7);
                TopologyBarControl.DrawRoundRect(g, border, card, 7);
                g.FillRectangle(accent, 0, 10, 4, Math.Max(8, Height - 20));
            }

            using (var titleFont = new Font(Font.FontFamily, 8f, FontStyle.Regular))
            using (var valueFont = new Font(Font.FontFamily, 13.5f, FontStyle.Bold))
            using (var subFont = new Font(Font.FontFamily, 7.6f, FontStyle.Regular))
            using (var tb = new SolidBrush(Color.FromArgb(100, 116, 139)))
            using (var vb = new SolidBrush(Color.FromArgb(15, 23, 42)))
            using (var sb = new SolidBrush(Color.FromArgb(71, 85, 105)))
            {
                var sf = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
                g.DrawString(title, titleFont, tb, new RectangleF(13, 8, Width - 20, 16), sf);
                g.DrawString(valueText, valueFont, vb, new RectangleF(13, 25, Width - 20, 26), sf);
                g.DrawString(subText, subFont, sb, new RectangleF(13, 52, Width - 20, 16), sf);
            }
        }
    }

    public class TelemetryChartControl : Control
    {
        private List<TelemetrySample> samples = new List<TelemetrySample>();
        private List<TelemetryEvent> events = new List<TelemetryEvent>();
        private long windowStartUnix;
        private long windowEndUnix;
        private int hoverIndex = -1;

        public TelemetryChartControl()
        {
            DoubleBuffered = true;
            SetStyle(ControlStyles.ResizeRedraw | ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
            BackColor = Color.White;
            Font = SystemFonts.MessageBoxFont;
        }

        public void SetData(List<TelemetrySample> sampleList, List<TelemetryEvent> eventList, long startUnix, long endUnix)
        {
            samples = sampleList ?? new List<TelemetrySample>();
            events = eventList ?? new List<TelemetryEvent>();
            windowStartUnix = startUnix;
            windowEndUnix = endUnix > startUnix ? endUnix : startUnix + 3600;
            if (hoverIndex >= samples.Count) hoverIndex = -1;
            Invalidate();
        }

        private Rectangle PlotRect
        {
            get { return new Rectangle(46, 20, Math.Max(40, Width - 94), Math.Max(40, Height - 44)); }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (samples.Count == 0 || !PlotRect.Contains(e.Location))
            {
                if (hoverIndex != -1) { hoverIndex = -1; Invalidate(); }
                return;
            }
            Rectangle pr = PlotRect;
            double span = Math.Max(1.0, windowEndUnix - windowStartUnix);
            int best = -1;
            double bestDist = double.MaxValue;
            for (int i = 0; i < samples.Count; i++)
            {
                double x = pr.Left + ((samples[i].T - windowStartUnix) / span) * pr.Width;
                double d = Math.Abs(e.X - x);
                if (d < bestDist)
                {
                    bestDist = d;
                    best = i;
                }
            }
            if (best != hoverIndex)
            {
                hoverIndex = best;
                Invalidate();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (hoverIndex != -1) { hoverIndex = -1; Invalidate(); }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

            Rectangle outer = new Rectangle(0, 0, Width - 1, Height - 1);
            using (var bg = new SolidBrush(Color.White))
            using (var border = new Pen(Color.FromArgb(203, 213, 225), 1f))
            {
                g.FillRectangle(bg, outer);
                g.DrawRectangle(border, outer);
            }

            Rectangle pr = PlotRect;
            if (samples.Count == 0)
            {
                using (var b = new SolidBrush(Color.FromArgb(148, 163, 184)))
                using (var f = new Font(Font.FontFamily, 9.5f))
                {
                    var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                    g.DrawString(L10n.T("Collecting telemetry samples... check back in a minute.", "正在收集遙測數據中，約 1 分鐘後顯示趨勢曲線..."), f, b, pr, sf);
                }
                return;
            }

            // Compute left Y ceiling (latency ms)
            long maxMs = 50;
            bool hasWifiRssi = false;
            for (int i = 0; i < samples.Count; i++)
            {
                TelemetrySample s = samples[i];
                if (s.ExtMs > maxMs) maxMs = s.ExtMs;
                if (s.GwMs > maxMs) maxMs = s.GwMs;
                if (s.Rssi < 0) hasWifiRssi = true;
            }
            maxMs = (long)(Math.Ceiling((maxMs * 1.15) / 25.0) * 25.0);
            if (maxMs < 50) maxMs = 50;

            double span = Math.Max(1.0, windowEndUnix - windowStartUnix);

            // Grid lines + left/right axis ticks
            using (var gridPen = new Pen(Color.FromArgb(241, 245, 249), 1f))
            using (var axisPen = new Pen(Color.FromArgb(203, 213, 225), 1f))
            using (var lblBrush = new SolidBrush(Color.FromArgb(100, 116, 139)))
            using (var rssiBrush = new SolidBrush(Color.FromArgb(124, 58, 237)))
            using (var axisFont = new Font(Font.FontFamily, 7.2f))
            {
                int rows = 4;
                for (int r = 0; r <= rows; r++)
                {
                    int y = pr.Bottom - (int)(r * pr.Height / (double)rows);
                    g.DrawLine(gridPen, pr.Left, y, pr.Right, y);
                    long msVal = (long)(maxMs * r / (double)rows);
                    g.DrawString(msVal + " ms", axisFont, lblBrush, new RectangleF(2, y - 8, pr.Left - 6, 16),
                        new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center });

                    if (hasWifiRssi)
                    {
                        int dbmVal = -90 + (int)Math.Round(65.0 * r / rows);
                        g.DrawString(dbmVal + " dBm", axisFont, rssiBrush, new RectangleF(pr.Right + 4, y - 8, Width - pr.Right - 6, 16),
                            new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center });
                    }
                }
                g.DrawRectangle(axisPen, pr);

                // X axis time ticks
                int xTicks = 5;
                bool showDate = (windowEndUnix - windowStartUnix) > 36 * 3600;
                for (int t = 0; t <= xTicks; t++)
                {
                    long unix = windowStartUnix + (long)(span * t / xTicks);
                    int x = pr.Left + (int)(pr.Width * t / (double)xTicks);
                    DateTime local = TelemetryStore.FromUnixSeconds(unix).ToLocalTime();
                    string txt = showDate ? local.ToString("MM/dd HH:mm") : local.ToString("HH:mm");
                    StringAlignment align = t == 0 ? StringAlignment.Near : (t == xTicks ? StringAlignment.Far : StringAlignment.Center);
                    float boxX = t == 0 ? x : (t == xTicks ? x - 72 : x - 36);
                    g.DrawString(txt, axisFont, lblBrush, new RectangleF(boxX, pr.Bottom + 4, 72, 16),
                        new StringFormat { Alignment = align, LineAlignment = StringAlignment.Near });
                }
            }

            // Red vertical outage bands where ExtMs < 0
            using (var outageBrush = new SolidBrush(Color.FromArgb(45, 239, 68, 68)))
            {
                for (int i = 0; i < samples.Count; i++)
                {
                    TelemetrySample s = samples[i];
                    if (s.ExtMs >= 0) continue;
                    int x = pr.Left + (int)Math.Max(0, Math.Min(pr.Width, ((s.T - windowStartUnix) / span) * pr.Width));
                    g.FillRectangle(outageBrush, x - 2, pr.Top + 1, 4, pr.Height - 2);
                }
            }

            // Plot series
            DrawSeries(g, pr, span, maxMs, Color.FromArgb(139, 92, 246), 1.4f, true, 2);   // RSSI dashed purple
            DrawSeries(g, pr, span, maxMs, Color.FromArgb(16, 185, 129), 1.7f, false, 1);  // Gateway ms green
            DrawSeries(g, pr, span, maxMs, Color.FromArgb(37, 99, 235), 2.0f, false, 0);   // External ms blue

            // Event markers along the top axis
            for (int i = 0; i < events.Count; i++)
            {
                TelemetryEvent ev = events[i];
                if (ev.T < windowStartUnix || ev.T > windowEndUnix) continue;
                if (ev.Kind == "ServiceStart" || ev.Kind == "Recovered" || ev.Kind == "ManualPause") continue;
                int x = pr.Left + (int)(((ev.T - windowStartUnix) / span) * pr.Width);
                Color mc = ev.Kind == "HealL1" ? Color.FromArgb(14, 165, 233)
                         : ev.Kind == "HealL2" ? Color.FromArgb(245, 158, 11)
                         : ev.Kind == "CaptivePortal" ? Color.FromArgb(139, 92, 246)
                         : Color.FromArgb(220, 38, 38);
                Point[] tri = { new Point(x, pr.Top + 9), new Point(x - 4, pr.Top + 2), new Point(x + 4, pr.Top + 2) };
                using (var mb = new SolidBrush(mc)) g.FillPolygon(mb, tri);
            }

            // Hover crosshair & tooltip
            if (hoverIndex >= 0 && hoverIndex < samples.Count)
            {
                TelemetrySample hs = samples[hoverIndex];
                int hx = pr.Left + (int)Math.Max(0, Math.Min(pr.Width, ((hs.T - windowStartUnix) / span) * pr.Width));
                using (var hp = new Pen(Color.FromArgb(148, 163, 184), 1f))
                {
                    hp.DashStyle = DashStyle.Dot;
                    g.DrawLine(hp, hx, pr.Top, hx, pr.Bottom);
                }
                if (hs.ExtMs >= 0) DrawDot(g, hx, MsToY(pr, hs.ExtMs, maxMs), Color.FromArgb(37, 99, 235));
                if (hs.GwMs >= 0) DrawDot(g, hx, MsToY(pr, hs.GwMs, maxMs), Color.FromArgb(16, 185, 129));
                if (hs.Rssi < 0) DrawDot(g, hx, RssiToY(pr, hs.Rssi), Color.FromArgb(139, 92, 246));

                DrawTooltip(g, pr, hx, hs);
            }
        }

        private void DrawSeries(Graphics g, Rectangle pr, double span, long maxMs, Color color, float width, bool dashed, int mode)
        {
            var seg = new List<PointF>();
            using (var pen = new Pen(color, width))
            {
                if (dashed) pen.DashStyle = DashStyle.Dash;
                pen.LineJoin = LineJoin.Round;

                for (int i = 0; i < samples.Count; i++)
                {
                    TelemetrySample s = samples[i];
                    if (s.T < windowStartUnix) continue;
                    bool valid = (mode == 0 && s.ExtMs >= 0) || (mode == 1 && s.GwMs >= 0) || (mode == 2 && s.Rssi < 0);
                    if (!valid)
                    {
                        FlushSegment(g, pen, color, seg);
                        continue;
                    }
                    float x = (float)(pr.Left + Math.Max(0, Math.Min(1.0, (s.T - windowStartUnix) / span)) * pr.Width);
                    float y = mode == 0 ? MsToY(pr, s.ExtMs, maxMs) : (mode == 1 ? MsToY(pr, s.GwMs, maxMs) : RssiToY(pr, s.Rssi));
                    seg.Add(new PointF(x, y));
                }
                FlushSegment(g, pen, color, seg);
            }
        }

        private static void FlushSegment(Graphics g, Pen pen, Color color, List<PointF> seg)
        {
            if (seg.Count >= 2) g.DrawLines(pen, seg.ToArray());
            else if (seg.Count == 1)
            {
                using (var b = new SolidBrush(color)) g.FillEllipse(b, seg[0].X - 2f, seg[0].Y - 2f, 4f, 4f);
            }
            seg.Clear();
        }

        private static float MsToY(Rectangle pr, long ms, long maxMs)
        {
            double clamped = Math.Max(0, Math.Min(maxMs, ms));
            return (float)(pr.Bottom - (clamped / maxMs) * pr.Height);
        }

        private static float RssiToY(Rectangle pr, int rssi)
        {
            double clamped = Math.Max(-90, Math.Min(-25, rssi));
            return (float)(pr.Bottom - ((clamped - (-90.0)) / 65.0) * pr.Height);
        }

        private static void DrawDot(Graphics g, int x, float y, Color c)
        {
            using (var b = new SolidBrush(c))
            using (var w = new Pen(Color.White, 1.5f))
            {
                g.FillEllipse(b, x - 4, y - 4, 8, 8);
                g.DrawEllipse(w, x - 4, y - 4, 8, 8);
            }
        }

        private void DrawTooltip(Graphics g, Rectangle pr, int hx, TelemetrySample s)
        {
            DateTime local = TelemetryStore.FromUnixSeconds(s.T).ToLocalTime();
            string wifiPart = !string.IsNullOrEmpty(s.Ssid)
                ? string.Format("{0} ({1}{2}, {3} dBm)", s.Ssid, s.Band, s.Ch > 0 ? " Ch" + s.Ch : "", s.Rssi)
                : (string.IsNullOrEmpty(s.Band) ? "--" : s.Band);
            string text = string.Format("{0:MM/dd HH:mm:ss}  [{1}]\n{2}\n{3} {4}  |  {5} {6}  |  DNS {7}  |  {8} {9}%",
                local, s.State, wifiPart,
                L10n.T("GW:", "閘道:"), s.GwMs >= 0 ? s.GwMs + "ms" : "X",
                L10n.T("Ext:", "外網:"), s.ExtMs >= 0 ? s.ExtMs + "ms" : "X",
                s.DnsMs >= 0 ? s.DnsMs + "ms" : "--",
                L10n.T("Loss:", "掉包:"), s.Loss);

            using (var f = new Font(Font.FontFamily, 7.8f))
            {
                SizeF sz = g.MeasureString(text, f);
                int w = (int)sz.Width + 14;
                int h = (int)sz.Height + 10;
                int tx = (hx + 12 + w <= pr.Right) ? hx + 12 : Math.Max(pr.Left + 2, hx - w - 12);
                int ty = pr.Top + 14;
                var box = new Rectangle(tx, ty, w, h);
                using (var bg = new SolidBrush(Color.FromArgb(240, 15, 23, 42)))
                using (var tb = new SolidBrush(Color.White))
                {
                    TopologyBarControl.FillRoundRect(g, bg, box, 5);
                    g.DrawString(text, f, tb, tx + 7, ty + 5);
                }
            }
        }
    }

    public class SettingsDialog : Form
    {
        private CheckBox chkEnable;
        private GroupBox grpSettings;
        private NumericUpDown nudInterval, nudMaxRetries, nudUpdateDays;
        private CheckBox chkUseMaxRetries, chkNotify;
        private ListBox lstTargets;
        private Button btnCheckUpdate;

        public Config EditedConfig { get; private set; }
        public event EventHandler CheckUpdateRequested;

        public SettingsDialog(Config currentConfig)
        {
            InitializeUI();
            FillControls(currentConfig ?? new Config());
        }

        public void SetUpdateButtonState(bool checking)
        {
            if (IsDisposed) return;
            btnCheckUpdate.Text = checking ? L10n.T("Checking...", "檢查中...") : L10n.T("Check now", "立即檢查");
            btnCheckUpdate.Enabled = !checking;
        }

        private void InitializeUI()
        {
            SuspendLayout();
            Font = SystemFonts.MessageBoxFont;
            Text = L10n.T("KickFox Settings", "KickFox 設定");
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            ShowInTaskbar = false;

            chkEnable = new CheckBox { Text = L10n.T("Enable monitoring", "啟用網路監控"), Location = new Point(16, 14), AutoSize = true };
            chkEnable.Font = new Font(Font, FontStyle.Bold);
            chkEnable.CheckedChanged += delegate { grpSettings.Enabled = chkEnable.Checked; };

            grpSettings = new GroupBox { Text = L10n.T("Monitor settings", "監控設定"), Location = new Point(16, 42), Size = new Size(408, 280) };
            var lblInterval = new Label { Text = L10n.T("Check interval (seconds):", "檢查間隔（秒）："), Location = new Point(16, 29), AutoSize = true };
            nudInterval = new NumericUpDown { Location = new Point(220, 26), Width = 80, Minimum = 10, Maximum = 86400 };
            chkUseMaxRetries = new CheckBox { Text = L10n.T("Max restart attempts:", "最多重啟次數："), Location = new Point(16, 59), AutoSize = true };
            nudMaxRetries = new NumericUpDown { Location = new Point(220, 57), Width = 80, Minimum = 0, Maximum = 100 };
            chkUseMaxRetries.CheckedChanged += delegate { nudMaxRetries.Enabled = chkUseMaxRetries.Checked; };

            chkNotify = new CheckBox { Text = L10n.T("Show desktop notification on auto-heal or outage", "自動修復或外網斷線時顯示桌面通知"), Location = new Point(16, 89), AutoSize = true };

            var lblTargets = new Label { Text = L10n.T("Ping targets (checked in order):", "Ping 目標（依序檢查）："), Location = new Point(16, 120), AutoSize = true };
            lstTargets = new ListBox { Location = new Point(16, 140), Size = new Size(280, 96), IntegralHeight = false };
            var btnUp = new Button { Text = L10n.T("Up", "上移"), Location = new Point(306, 140), Size = new Size(86, 28) };
            btnUp.Click += delegate { MoveTarget(-1); };
            var btnDown = new Button { Text = L10n.T("Down", "下移"), Location = new Point(306, 172), Size = new Size(86, 28) };
            btnDown.Click += delegate { MoveTarget(1); };
            var btnAdd = new Button { Text = L10n.T("Add target", "新增目標"), Location = new Point(16, 240), Size = new Size(136, 28) };
            btnAdd.Click += delegate
            {
                using (var dlg = new TargetInputDialog())
                {
                    if (dlg.ShowDialog(this) == DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.TargetIP)) lstTargets.Items.Add(dlg.TargetIP);
                }
            };
            var btnRemove = new Button { Text = L10n.T("Remove target", "移除目標"), Location = new Point(160, 240), Size = new Size(136, 28) };
            btnRemove.Click += delegate { if (lstTargets.SelectedIndex >= 0) lstTargets.Items.RemoveAt(lstTargets.SelectedIndex); };
            grpSettings.Controls.AddRange(new Control[] { lblInterval, nudInterval, chkUseMaxRetries, nudMaxRetries, chkNotify, lblTargets, lstTargets, btnUp, btnDown, btnAdd, btnRemove });

            var grpUpdate = new GroupBox { Text = L10n.T("Updates", "更新"), Location = new Point(16, 330), Size = new Size(408, 64) };
            var lblUpdate = new Label { Text = L10n.T("Check every (days, 0 = each start):", "檢查間隔（天，0 = 每次啟動）："), Location = new Point(16, 29), AutoSize = true };
            nudUpdateDays = new NumericUpDown { Location = new Point(220, 26), Width = 60, Minimum = 0, Maximum = 365 };
            btnCheckUpdate = new Button { Text = L10n.T("Check now", "立即檢查"), Location = new Point(296, 23), Size = new Size(96, 28) };
            btnCheckUpdate.Click += delegate
            {
                if (CheckUpdateRequested != null) CheckUpdateRequested(this, EventArgs.Empty);
            };
            grpUpdate.Controls.AddRange(new Control[] { lblUpdate, nudUpdateDays, btnCheckUpdate });

            var btnOk = new Button { Text = L10n.T("OK", "確定"), Location = new Point(262, 408), Size = new Size(78, 28) };
            btnOk.Click += delegate
            {
                EditedConfig = BuildConfig();
                DialogResult = DialogResult.OK;
                Close();
            };
            var btnCancel = new Button { Text = L10n.T("Cancel", "取消"), Location = new Point(346, 408), Size = new Size(78, 28) };
            btnCancel.Click += delegate { DialogResult = DialogResult.Cancel; Close(); };
            AcceptButton = btnOk;
            CancelButton = btnCancel;

            Controls.AddRange(new Control[] { chkEnable, grpSettings, grpUpdate, btnOk, btnCancel });

            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(440, 448);
            ResumeLayout(false);
            PerformLayout();
        }

        private void FillControls(Config config)
        {
            chkEnable.Checked = config.IsEnabled;
            nudInterval.Value = Clamp(config.CheckIntervalSeconds, nudInterval);
            chkUseMaxRetries.Checked = config.UseMaxRetries;
            nudMaxRetries.Value = Clamp(config.MaxRetries, nudMaxRetries);
            nudMaxRetries.Enabled = config.UseMaxRetries;
            chkNotify.Checked = config.NotifyOnEvents;
            nudUpdateDays.Value = Clamp(config.UpdateCheckDays, nudUpdateDays);
            lstTargets.Items.Clear();
            foreach (string t in config.PingTargets) lstTargets.Items.Add(t);
            grpSettings.Enabled = config.IsEnabled;
        }

        private Config BuildConfig()
        {
            var c = new Config();
            c.IsEnabled = chkEnable.Checked;
            c.CheckIntervalSeconds = (int)nudInterval.Value;
            c.UseMaxRetries = chkUseMaxRetries.Checked;
            c.MaxRetries = (int)nudMaxRetries.Value;
            c.NotifyOnEvents = chkNotify.Checked;
            c.UpdateCheckDays = (int)nudUpdateDays.Value;
            c.PingTargets = new List<string>();
            foreach (object item in lstTargets.Items) c.PingTargets.Add(item.ToString());
            return c;
        }

        private void MoveTarget(int delta)
        {
            int i = lstTargets.SelectedIndex;
            int j = i + delta;
            if (i < 0 || j < 0 || j >= lstTargets.Items.Count) return;
            object item = lstTargets.Items[i];
            lstTargets.Items.RemoveAt(i);
            lstTargets.Items.Insert(j, item);
            lstTargets.SelectedIndex = j;
        }

        private static decimal Clamp(int value, NumericUpDown nud)
        {
            return Math.Max(nud.Minimum, Math.Min(nud.Maximum, value));
        }
    }
}
