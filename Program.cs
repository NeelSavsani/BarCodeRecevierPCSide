// Program.cs  (WinForms .NET Framework 4.8)
// NuGet required: ZXing.Net (for QR generation)
// This app:
// 1) Shows a QR to pair mobile (contains http://<PC_LAN_IP>:5055/scan/)
// 2) Runs HttpListener on http://+:5055/scan/  (POST {"barcode":"..."})
// 3) Provides /health/ endpoint (GET -> OK)
// 4) Optional UDP broadcast on port 5056: "PC_FOUND|<ip>|5055" every 2 sec
// 5) Uses a UI timer to SendKeys into the currently focused app

using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using ZXing;
using ZXing.QrCode;

namespace BarcodeReceiverPC
{
    static class Program
    {
        [STAThread]
        static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new ReceiverForm());
        }
    }

    public class ReceiverForm : Form
    {
        // ---- Settings ----
        private const int HttpPort = 5055;
        private const int UdpPort = 5056;

        // HttpListener prefixes (use + so it works on LAN)
        private readonly string _scanPrefix = $"http://+:{HttpPort}/scan/";
        private readonly string _healthPrefix = $"http://+:{HttpPort}/health/";

        // ---- UI ----
        private readonly PictureBox _qrBox = new PictureBox();
        private readonly Label _lblTitle = new Label();
        private readonly Label _lblUrl = new Label();
        private readonly Label _lblStatus = new Label();

        private readonly System.Windows.Forms.Timer _uiTimer = new System.Windows.Forms.Timer();

        // ---- Queue for SendKeys ----
        private readonly Queue<string> _queue = new Queue<string>();
        private readonly object _queueLock = new object();

        // ---- Server ----
        private HttpListener _listener;
        private Thread _listenerThread;

        // ---- UDP broadcaster (optional) ----
        private System.Windows.Forms.Timer _udpTimer;
        private UdpClient _udp;

        // PC IP shown in QR
        private string _pcIp;

        public ReceiverForm()
        {
            Text = "Barcode Receiver PC";
            Width = 520;
            Height = 620;
            StartPosition = FormStartPosition.CenterScreen;

            // Layout
            _lblTitle.Dock = DockStyle.Top;
            _lblTitle.Height = 44;
            _lblTitle.Font = new Font("Segoe UI", 12, FontStyle.Bold);
            _lblTitle.TextAlign = ContentAlignment.MiddleCenter;
            _lblTitle.Text = "Scan this QR from Mobile App to Pair";

            _lblUrl.Dock = DockStyle.Top;
            _lblUrl.Height = 44;
            _lblUrl.Font = new Font("Consolas", 10, FontStyle.Regular);
            _lblUrl.TextAlign = ContentAlignment.MiddleCenter;

            _lblStatus.Dock = DockStyle.Bottom;
            _lblStatus.Height = 44;
            _lblStatus.Font = new Font("Segoe UI", 10, FontStyle.Regular);
            _lblStatus.TextAlign = ContentAlignment.MiddleCenter;
            _lblStatus.Text = "Status: Waiting...";

            _qrBox.Dock = DockStyle.Fill;
            _qrBox.SizeMode = PictureBoxSizeMode.Zoom;
            _qrBox.BackColor = Color.White;

            Controls.Add(_qrBox);
            Controls.Add(_lblUrl);
            Controls.Add(_lblTitle);
            Controls.Add(_lblStatus);

            // Build QR (needs LAN IP)
            _pcIp = GetBestLanIPv4() ?? "127.0.0.1";
            var qrUrl = $"http://{_pcIp}:{HttpPort}/scan/";
            _lblUrl.Text = qrUrl;
            _qrBox.Image = GenerateQrBitmap(qrUrl);

            // Start HTTP server
            StartHttpServer();

            // UI timer: SendKeys safely on UI thread
            _uiTimer.Interval = 80;
            _uiTimer.Tick += (s, e) => FlushQueueToFocusedApp();
            _uiTimer.Start();

            // Optional: UDP broadcast so mobile can auto-detect PC
            StartUdpBroadcast();

            FormClosing += (s, e) => Cleanup();
        }

        // ---------------------------
        // HTTP SERVER
        // ---------------------------
        private void StartHttpServer()
        {
            _listener = new HttpListener();
            _listener.Prefixes.Add(_scanPrefix);
            _listener.Prefixes.Add(_healthPrefix);

            try
            {
                _listener.Start();
            }
            catch (HttpListenerException ex)
            {
                MessageBox.Show(
                    "Failed to start HttpListener.\n\n" +
                    "Most common reasons:\n" +
                    "1) Need URL reservation for this port\n" +
                    "2) Firewall blocked\n\n" +
                    $"Error: {ex.Message}",
                    "Receiver Error",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error
                );
                throw;
            }

            _listenerThread = new Thread(ListenLoop) { IsBackground = true };
            _listenerThread.Start();

            _lblStatus.Text = $"Status: Listening on http://{_pcIp}:{HttpPort}/scan/";
        }

        private void ListenLoop()
        {
            while (_listener != null && _listener.IsListening)
            {
                HttpListenerContext ctx = null;
                try
                {
                    ctx = _listener.GetContext(); // blocks
                    HandleRequest(ctx);
                }
                catch
                {
                    // listener stopped or request failed; ignore and continue
                    try { ctx?.Response?.Close(); } catch { }
                }
            }
        }

        private void HandleRequest(HttpListenerContext ctx)
        {
            var path = (ctx.Request.Url.AbsolutePath ?? "").Trim('/').ToLowerInvariant();

            // /health/ => OK
            if (path == "health")
            {
                WriteText(ctx, 200, "OK");
                return;
            }

            // /scan/ => POST JSON {"barcode":"..."}
            if (path == "scan")
            {
                if (!string.Equals(ctx.Request.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase))
                {
                    WriteText(ctx, 405, "Only POST allowed");
                    return;
                }

                string body;
                using (var reader = new StreamReader(ctx.Request.InputStream, ctx.Request.ContentEncoding))
                    body = reader.ReadToEnd();

                // very small JSON parser (no external dependency)
                var barcode = ExtractBarcodeFromJson(body);

                if (string.IsNullOrWhiteSpace(barcode))
                {
                    WriteText(ctx, 400, "Missing barcode");
                    return;
                }

                lock (_queueLock) _queue.Enqueue(barcode);

                BeginInvoke((Action)(() =>
                {
                    _lblStatus.Text = $"Status: Received → {barcode}";
                }));

                WriteText(ctx, 200, "OK");
                return;
            }

            // unknown
            WriteText(ctx, 404, "Not found");
        }

        private static void WriteText(HttpListenerContext ctx, int status, string text)
        {
            try
            {
                var buffer = Encoding.UTF8.GetBytes(text ?? "");
                ctx.Response.StatusCode = status;
                ctx.Response.ContentType = "text/plain";
                ctx.Response.ContentEncoding = Encoding.UTF8;
                ctx.Response.OutputStream.Write(buffer, 0, buffer.Length);
            }
            catch { }
            finally
            {
                try { ctx.Response.Close(); } catch { }
            }
        }

        // Minimal JSON extraction for {"barcode":"123"} (supports spaces)
        private static string ExtractBarcodeFromJson(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return null;

            // Find "barcode"
            var key = "\"barcode\"";
            var i = json.IndexOf(key, StringComparison.OrdinalIgnoreCase);
            if (i < 0) return null;

            // find ':' after key
            var colon = json.IndexOf(':', i + key.Length);
            if (colon < 0) return null;

            // skip spaces
            var p = colon + 1;
            while (p < json.Length && char.IsWhiteSpace(json[p])) p++;

            // value can be "text" or raw
            if (p < json.Length && json[p] == '"')
            {
                p++;
                var end = json.IndexOf('"', p);
                if (end < 0) return null;
                return json.Substring(p, end - p);
            }
            else
            {
                // raw token until , or }
                var end = p;
                while (end < json.Length && json[end] != ',' && json[end] != '}' && json[end] != '\n' && json[end] != '\r')
                    end++;
                return json.Substring(p, end - p).Trim();
            }
        }

        // ---------------------------
        // SENDKEYS ON UI THREAD
        // ---------------------------
        private void FlushQueueToFocusedApp()
        {
            List<string> batch = null;

            lock (_queueLock)
            {
                if (_queue.Count == 0) return;
                batch = new List<string>(_queue.Count);
                while (_queue.Count > 0) batch.Add(_queue.Dequeue());
            }

            foreach (var code in batch)
            {
                try
                {
                    // Type into currently focused app
                    SendKeys.SendWait(code);

                    // If you want Enter after each scan, uncomment:
                    // SendKeys.SendWait("{ENTER}");
                }
                catch (Exception ex)
                {
                    _lblStatus.Text = "SendKeys error: " + ex.Message;
                }
            }
        }

        // ---------------------------
        // UDP BROADCAST (AUTO-DETECT)
        // ---------------------------
        private void StartUdpBroadcast()
        {
            try
            {
                _udp = new UdpClient();
                _udp.EnableBroadcast = true;

                _udpTimer = new System.Windows.Forms.Timer();
                _udpTimer.Interval = 2000; // every 2 sec
                _udpTimer.Tick += (s, e) =>
                {
                    try
                    {
                        var msg = $"PC_FOUND|{_pcIp}|{HttpPort}";
                        var data = Encoding.UTF8.GetBytes(msg);
                        _udp.Send(data, data.Length, new IPEndPoint(IPAddress.Broadcast, UdpPort));
                    }
                    catch { }
                };
                _udpTimer.Start();
            }
            catch
            {
                // ignore; app still works using QR
            }
        }

        // ---------------------------
        // QR GENERATION
        // ---------------------------
        private static Bitmap GenerateQrBitmap(string text)
        {
            var options = new QrCodeEncodingOptions
            {
                Height = 380,
                Width = 380,
                Margin = 1
            };

            var writer = new BarcodeWriter
            {
                Format = BarcodeFormat.QR_CODE,
                Options = options
            };

            return writer.Write(text);
        }

        // ---------------------------
        // IP HELPERS
        // ---------------------------
        private static string GetBestLanIPv4()
        {
            try
            {
                var addrs = Dns.GetHostEntry(Dns.GetHostName())
                    .AddressList
                    .Where(a => a.AddressFamily == AddressFamily.InterNetwork)
                    .Select(a => a.ToString())
                    .ToList();

                // Prefer private LAN ranges
                string pick = addrs.FirstOrDefault(IsPrivateIPv4);
                return pick ?? addrs.FirstOrDefault();
            }
            catch
            {
                return null;
            }
        }

        private static bool IsPrivateIPv4(string ip)
        {
            if (string.IsNullOrWhiteSpace(ip)) return false;
            return ip.StartsWith("10.") ||
                   ip.StartsWith("192.168.") ||
                   ip.StartsWith("172.16.") || ip.StartsWith("172.17.") || ip.StartsWith("172.18.") || ip.StartsWith("172.19.") ||
                   ip.StartsWith("172.2") || ip.StartsWith("172.30.") || ip.StartsWith("172.31.");
        }

        // ---------------------------
        // CLEANUP
        // ---------------------------
        private void Cleanup()
        {
            try { _udpTimer?.Stop(); } catch { }
            try { _udp?.Close(); } catch { }

            try { _uiTimer?.Stop(); } catch { }

            try
            {
                if (_listener != null)
                {
                    _listener.Stop();
                    _listener.Close();
                }
            }
            catch { }

            _listener = null;

            try
            {
                if (_listenerThread != null && _listenerThread.IsAlive)
                    _listenerThread.Join(300);
            }
            catch { }
        }
    }
}
