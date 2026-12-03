using System;
using System.Diagnostics;
using System.Drawing;
using System.Threading;
using System.Windows.Forms;

namespace ScreenDict.Bench
{
    /// <summary>Borderless, non-activating form that measures the first paint.</summary>
    public sealed class RenderProbe : IDisposable
    {
        private const int WsExNoActivate = 0x08000000;
        private const int WsExToolWindow = 0x00000080;

        private sealed class ProbeForm : Form
        {
            private readonly ManualResetEvent _painted = new ManualResetEvent(false);
            private readonly Stopwatch _watch = new Stopwatch();
            private readonly string _text;
            private bool _first = true;
            private bool _started;

            public ProbeForm(string text)
            {
                _text = text ?? "";
                FormBorderStyle = FormBorderStyle.None;
                ShowInTaskbar = false;
                StartPosition = FormStartPosition.Manual;
                Location = new Point(8, 8);
                Size = new Size(560, 120);
                BackColor = Color.White;
                DoubleBuffered = false;
            }

            public double PaintMs { get; private set; }

            public bool WaitPainted(int timeoutMs)
            {
                return _painted.WaitOne(timeoutMs);
            }

            public void Start()
            {
                _watch.Start();
                _started = true;
                Show();
                Update(); // synchronous first WM_PAINT instead of waiting for the message pump
            }

            protected override CreateParams CreateParams
            {
                get
                {
                    var cp = base.CreateParams;
                    cp.ExStyle |= WsExNoActivate | WsExToolWindow;
                    return cp;
                }
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                base.OnPaint(e);
                if (_text.Length > 0)
                {
                    using (var font = new Font("Arial", 16f, FontStyle.Regular, GraphicsUnit.Point))
                    using (var brush = new SolidBrush(Color.Black))
                    {
                        e.Graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                        e.Graphics.DrawString(_text, font, brush, new PointF(10f, 10f));
                    }
                }

                if (_first && _started)
                {
                    _first = false;
                    PaintMs = _watch.Elapsed.TotalMilliseconds;
                    _painted.Set();
                }
            }
        }

        public bool Painted { get; private set; }
        public double PaintMs { get; private set; }
        public bool ForegroundUnchanged { get; private set; }
        public string Text { get; private set; }

        /// <summary>Must run on an STA thread. Pumps messages itself; no Application.Run.</summary>
        public static RenderProbe Measure(string text, int timeoutMs = 3000)
        {
            var probe = new RenderProbe { Text = text ?? "" };
            var handleBefore = Native.GetForegroundWindow();

            var form = new ProbeForm(probe.Text);
            try
            {
                form.Start();
                var deadline = Environment.TickCount + timeoutMs;
                while (!form.WaitPainted(0) && Environment.TickCount < deadline)
                {
                    Application.DoEvents();
                    Thread.Sleep(1);
                }
                probe.Painted = form.WaitPainted(0);
                probe.PaintMs = form.PaintMs;

                var handleAfter = Native.GetForegroundWindow();
                probe.ForegroundUnchanged = handleBefore == handleAfter;
            }
            finally
            {
                form.Close();
                Application.DoEvents();
                form.Dispose();
                Application.DoEvents();
            }
            return probe;
        }

        public void Dispose()
        {
        }
    }
}