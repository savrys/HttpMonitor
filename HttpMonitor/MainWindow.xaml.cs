using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using LiveCharts;
using LiveCharts.Wpf;
using Microsoft.Win32;

namespace HttpMonitor
{
    public partial class MainWindow : Window
    {
        // ── Server state ──────────────────────────────────────────
        private HttpListener? _listener;
        private CancellationTokenSource? _cts;
        private DateTime _serverStartTime;
        private bool _serverRunning = false;

        // ── Statistics ────────────────────────────────────────────
        private int _getCount = 0;
        private int _postCount = 0;
        private readonly List<double> _processingTimes = new();
        private readonly ConcurrentDictionary<string, string> _messages = new();
        private int _msgIdCounter = 0;

        // ── Logs ──────────────────────────────────────────────────
        private readonly List<LogEntry> _allLogs = new();
        private string _currentFilter = "All";

        // ── Chart ─────────────────────────────────────────────────
        private readonly ChartValues<double> _chartValues = new();
        private readonly Queue<int> _minuteBuckets = new();
        private int _requestsThisInterval = 0;
        private DispatcherTimer? _chartTimer;
        private DispatcherTimer? _uptimeTimer;

        // ── HTTP Client ───────────────────────────────────────────
        private static readonly HttpClient _httpClient = new()
        {
            Timeout = TimeSpan.FromSeconds(15)
        };

        // ─────────────────────────────────────────────────────────
        public MainWindow()
        {
            InitializeComponent();
            Loaded += MainWindow_Loaded;
        }

        private void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            // Initialize chart data after UI is fully ready
            for (int i = 0; i < 15; i++)
            {
                _chartValues.Add(0);
                _minuteBuckets.Enqueue(0);
            }
            ChartSeries.Values = _chartValues;

            _chartTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
            _chartTimer.Tick += ChartTimer_Tick;

            _uptimeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _uptimeTimer.Tick += UptimeTimer_Tick;
        }

        // ══════════════════════════════════════════════════════════
        //  SERVER
        // ══════════════════════════════════════════════════════════

        private void BtnStartServer_Click(object sender, RoutedEventArgs e)
        {
            if (!int.TryParse(TxtPort.Text.Trim(), out int port) || port < 1 || port > 65535)
            {
                MessageBox.Show("Please enter a valid port number (1–65535).", "Invalid Port",
                                MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            try
            {
                _listener = new HttpListener();
                _listener.Prefixes.Add($"http://localhost:{port}/");
                _listener.Start();

                _serverRunning = true;
                _serverStartTime = DateTime.Now;
                _cts = new CancellationTokenSource();

                BtnStartServer.IsEnabled = false;
                BtnStopServer.IsEnabled = true;
                TxtPort.IsEnabled = false;
                StatusIndicator.Text = $"   ONLINE  :  {port}";
                StatusIndicator.Foreground = System.Windows.Media.Brushes.LimeGreen;

                _chartTimer?.Start();
                _uptimeTimer?.Start();

                AppendLog($"[SERVER] Started on http://localhost:{port}/", "SYSTEM");

                Task.Run(() => ListenLoop(_cts.Token));
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Failed to start server:\n{ex.Message}\n\nMake sure to run Visual Studio as Administrator.",
                                "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void BtnStopServer_Click(object sender, RoutedEventArgs e)
        {
            StopServer();
        }

        private void StopServer()
        {
            _cts?.Cancel();
            try { _listener?.Stop(); } catch { }
            try { _listener?.Close(); } catch { }
            _serverRunning = false;

            Dispatcher.Invoke(() =>
            {
                BtnStartServer.IsEnabled = true;
                BtnStopServer.IsEnabled = false;
                TxtPort.IsEnabled = true;
                StatusIndicator.Text = "   OFFLINE";
                StatusIndicator.Foreground = System.Windows.Media.Brushes.Tomato;
                _chartTimer?.Stop();
                _uptimeTimer?.Stop();
                AppendLog("[SERVER] Stopped.", "SYSTEM");
            });
        }

        private async Task ListenLoop(CancellationToken token)
        {
            while (!token.IsCancellationRequested && _listener != null && _listener.IsListening)
            {
                try
                {
                    var context = await _listener.GetContextAsync();
                    _ = Task.Run(() => HandleRequest(context));
                }
                catch (HttpListenerException) { break; }
                catch (ObjectDisposedException) { break; }
                catch (Exception ex)
                {
                    Dispatcher.Invoke(() => AppendLog($"[ERROR] {ex.Message}", "SYSTEM"));
                }
            }
        }

        private async Task HandleRequest(HttpListenerContext context)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var req = context.Request;
            var res = context.Response;
            int statusCode = 200;

            string method = req.HttpMethod;
            string url = req.Url?.PathAndQuery ?? "/";
            string headers = string.Join(", ", req.Headers.AllKeys
                .Where(k => k != null)
                .Select(k => $"{k}: {req.Headers[k]}"));
            string body = "";

            try
            {
                if (method == "GET")
                {
                    Interlocked.Increment(ref _getCount);
                    Interlocked.Increment(ref _requestsThisInterval);

                    var payload = new
                    {
                        status = "running",
                        uptime = (DateTime.Now - _serverStartTime).ToString(@"hh\:mm\:ss"),
                        get_requests = _getCount,
                        post_requests = _postCount,
                        stored_messages = _messages.Count
                    };
                    string json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
                    byte[] buf = Encoding.UTF8.GetBytes(json);
                    res.ContentType = "application/json";
                    res.StatusCode = 200;
                    await res.OutputStream.WriteAsync(buf);
                }
                else if (method == "POST")
                {
                    Interlocked.Increment(ref _postCount);
                    Interlocked.Increment(ref _requestsThisInterval);

                    using var reader = new StreamReader(req.InputStream, req.ContentEncoding);
                    body = await reader.ReadToEndAsync();

                    string id = $"msg-{Interlocked.Increment(ref _msgIdCounter)}";
                    _messages[id] = body;

                    var payload = new { id, received = true, timestamp = DateTime.Now.ToString("O") };
                    string json = JsonSerializer.Serialize(payload);
                    byte[] buf = Encoding.UTF8.GetBytes(json);
                    res.ContentType = "application/json";
                    res.StatusCode = 201;
                    statusCode = 201;
                    await res.OutputStream.WriteAsync(buf);
                }
                else
                {
                    res.StatusCode = 405;
                    statusCode = 405;
                    byte[] buf = Encoding.UTF8.GetBytes("{\"error\":\"Method not allowed\"}");
                    await res.OutputStream.WriteAsync(buf);
                }
            }
            catch (Exception ex)
            {
                try
                {
                    res.StatusCode = 500;
                    statusCode = 500;
                    byte[] buf = Encoding.UTF8.GetBytes($"{{\"error\":\"{ex.Message}\"}}");
                    await res.OutputStream.WriteAsync(buf);
                }
                catch { }
            }
            finally
            {
                try { res.OutputStream.Close(); } catch { }
                sw.Stop();

                double elapsed = sw.Elapsed.TotalMilliseconds;
                lock (_processingTimes) { _processingTimes.Add(elapsed); }

                Dispatcher.Invoke(() =>
                {
                    string logBody = body.Length > 0 ? $"\n  Body: {body}" : "";
                    AppendLog(
                        $"[{method}] {url} -> {statusCode}  ({elapsed:F1}ms)\n  Headers: {headers}{logBody}",
                        method);
                    UpdateStats();
                });
            }
        }

        // ══════════════════════════════════════════════════════════
        //  CLIENT
        // ══════════════════════════════════════════════════════════

        private async void BtnSend_Click(object sender, RoutedEventArgs e)
        {
            string url = TxtUrl.Text.Trim();
            if (string.IsNullOrEmpty(url))
            {
                MessageBox.Show("Please enter a URL.");
                return;
            }

            BtnSend.IsEnabled = false;
            TxtResponse.Text = "Sending...";

            try
            {
                string method = (CmbMethod.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "GET";
                HttpResponseMessage response;

                if (method == "POST")
                {
                    var content = new StringContent(TxtBody.Text, Encoding.UTF8, "application/json");
                    response = await _httpClient.PostAsync(url, content);
                }
                else
                {
                    response = await _httpClient.GetAsync(url);
                }

                string responseBody = await response.Content.ReadAsStringAsync();

                // Pretty-print JSON if possible
                try
                {
                    using var doc = JsonDocument.Parse(responseBody);
                    responseBody = JsonSerializer.Serialize(doc.RootElement,
                        new JsonSerializerOptions { WriteIndented = true });
                }
                catch { /* not JSON, show as-is */ }

                TxtResponse.Text = $"Status: {(int)response.StatusCode} {response.ReasonPhrase}\n\n{responseBody}";
                AppendLog($"[CLIENT] {method} {url} -> {(int)response.StatusCode}", method);
            }
            catch (Exception ex)
            {
                TxtResponse.Text = $"Error: {ex.Message}";
                AppendLog($"[CLIENT ERROR] {ex.Message}", "SYSTEM");
            }
            finally
            {
                BtnSend.IsEnabled = true;
            }
        }

        private void CmbMethod_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (TxtBody == null || CmbMethod == null) return;
            string? method = (CmbMethod.SelectedItem as ComboBoxItem)?.Content?.ToString();
            TxtBody.IsEnabled = method == "POST";
        }

        // ══════════════════════════════════════════════════════════
        //  LOGS
        // ══════════════════════════════════════════════════════════

        private void AppendLog(string text, string method)
        {
            if (TxtLogs == null) return;

            var entry = new LogEntry
            {
                Timestamp = DateTime.Now,
                Text = $"[{DateTime.Now:HH:mm:ss}] {text}",
                Method = method
            };
            _allLogs.Add(entry);

            bool show = _currentFilter == "All"
                || (_currentFilter == "GET" && method == "GET")
                || (_currentFilter == "POST" && method == "POST")
                || method == "SYSTEM";

            if (show)
            {
                TxtLogs.AppendText(entry.Text + "\n" + new string('-', 60) + "\n");
                TxtLogs.ScrollToEnd();
            }

            if (TxtLastRequest != null)
                TxtLastRequest.Text = $"Last request: {DateTime.Now:HH:mm:ss}";
        }

        private void CmbFilter_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            _currentFilter = (CmbFilter.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "All";
            RefreshLogs();
        }

        private void RefreshLogs()
        {
            if (TxtLogs == null) return;
            TxtLogs.Clear();
            foreach (var entry in _allLogs)
            {
                if (_currentFilter == "All"
                    || entry.Method == _currentFilter
                    || entry.Method == "SYSTEM")
                {
                    TxtLogs.AppendText(entry.Text + "\n" + new string('-', 60) + "\n");
                }
            }
            TxtLogs.ScrollToEnd();
        }

        private void BtnSaveLogs_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new SaveFileDialog
            {
                FileName = "logs.txt",
                DefaultExt = ".txt",
                Filter = "Text files|*.txt|All files|*.*"
            };
            if (dlg.ShowDialog() == true)
            {
                File.WriteAllLines(dlg.FileName,
                    _allLogs.Select(l => l.Text),
                    Encoding.UTF8);
                MessageBox.Show($"Logs saved to:\n{dlg.FileName}", "Saved",
                                MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }

        // ══════════════════════════════════════════════════════════
        //  STATS & TIMERS
        // ══════════════════════════════════════════════════════════

        private void UpdateStats()
        {
            if (TxtGetCount == null) return;

            TxtGetCount.Text = _getCount.ToString();
            TxtPostCount.Text = _postCount.ToString();

            double avg;
            lock (_processingTimes)
            {
                avg = _processingTimes.Count > 0 ? _processingTimes.Average() : 0;
            }
            TxtAvgTime.Text = $"{avg:F0}ms";
            TxtMsgCount.Text = $"Stored messages: {_messages.Count}";
        }

        private void ChartTimer_Tick(object? sender, EventArgs e)
        {
            int count = Interlocked.Exchange(ref _requestsThisInterval, 0);
            _minuteBuckets.Enqueue(count);
            if (_minuteBuckets.Count > 15) _minuteBuckets.Dequeue();

            _chartValues.Clear();
            foreach (var v in _minuteBuckets) _chartValues.Add(v);
        }

        private void UptimeTimer_Tick(object? sender, EventArgs e)
        {
            if (_serverRunning && TxtUptime != null)
            {
                var span = DateTime.Now - _serverStartTime;
                TxtUptime.Text = $"Uptime: {span:hh\\:mm\\:ss}";
            }
        }

        protected override void OnClosed(EventArgs e)
        {
            StopServer();
            base.OnClosed(e);
        }
    }

    public class LogEntry
    {
        public DateTime Timestamp { get; set; }
        public string Text { get; set; } = "";
        public string Method { get; set; } = "";
    }
}
