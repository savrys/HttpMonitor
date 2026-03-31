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
        // ── Состояние сервера ─────────────────────────────────────
        private HttpListener? _listener;
        private CancellationTokenSource? _cts;
        private DateTime _serverStartTime;
        private bool _serverRunning = false;

        // ── Статистика ────────────────────────────────────────────
        private int _getCount = 0;
        private int _postCount = 0;
        private readonly List<double> _processingTimes = new();
        private readonly ConcurrentDictionary<string, string> _messages = new();
        private int _msgIdCounter = 0;

        // ── Логи ──────────────────────────────────────────────────
        private readonly List<LogEntry> _allLogs = new();
        private string _currentFilter = "Все";

        // ── График ────────────────────────────────────────────────
        private readonly ChartValues<double> _chartValues = new();
        private readonly Queue<int> _intervalBuckets = new();
        private int _requestsThisInterval = 0;
        private DispatcherTimer? _chartTimer;
        private DispatcherTimer? _uptimeTimer;

        // ── HTTP-клиент ───────────────────────────────────────────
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
            for (int i = 0; i < 15; i++)
            {
                _chartValues.Add(0);
                _intervalBuckets.Enqueue(0);
            }
            ChartSeries.Values = _chartValues;

            _chartTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
            _chartTimer.Tick += ChartTimer_Tick;

            _uptimeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _uptimeTimer.Tick += UptimeTimer_Tick;
        }

        // ══════════════════════════════════════════════════════════
        //  СЕРВЕР
        // ══════════════════════════════════════════════════════════

        private void BtnStartServer_Click(object sender, RoutedEventArgs e)
        {
            if (!int.TryParse(TxtPort.Text.Trim(), out int port) || port < 1 || port > 65535)
            {
                MessageBox.Show("Введите корректный номер порта (1–65535).", "Неверный порт",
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
                StatusIndicator.Text = $"   РАБОТАЕТ  :  {port}";
                StatusIndicator.Foreground = System.Windows.Media.Brushes.LimeGreen;

                _chartTimer?.Start();
                _uptimeTimer?.Start();

                AppendLog($"[СЕРВЕР] Запущен на http://localhost:{port}/", "SYSTEM");

                Task.Run(() => ListenLoop(_cts.Token));
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    $"Не удалось запустить сервер:\n{ex.Message}\n\nЗапустите Visual Studio от имени администратора.",
                    "Ошибка", MessageBoxButton.OK, MessageBoxImage.Error);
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
                StatusIndicator.Text = "   ОТКЛЮЧЁН";
                StatusIndicator.Foreground = System.Windows.Media.Brushes.Tomato;
                _chartTimer?.Stop();
                _uptimeTimer?.Stop();
                AppendLog("[СЕРВЕР] Остановлен.", "SYSTEM");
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
                    Dispatcher.Invoke(() => AppendLog($"[ОШИБКА] {ex.Message}", "SYSTEM"));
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
                        status = "rabotaet",
                        vremya_raboti = (DateTime.Now - _serverStartTime).ToString(@"hh\:mm\:ss"),
                        get_zaprosov = _getCount,
                        post_zaprosov = _postCount,
                        soobsheniy_soxraneno = _messages.Count
                    };
                    string json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
                    byte[] buf = Encoding.UTF8.GetBytes(json);
                    res.ContentType = "application/json; charset=utf-8";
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

                    var payload = new { id, получено = true, время = DateTime.Now.ToString("O") };
                    string json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
                    byte[] buf = Encoding.UTF8.GetBytes(json);
                    res.ContentType = "application/json; charset=utf-8";
                    res.StatusCode = 201;
                    statusCode = 201;
                    await res.OutputStream.WriteAsync(buf);
                }
                else
                {
                    res.StatusCode = 405;
                    statusCode = 405;
                    byte[] buf = Encoding.UTF8.GetBytes("{\"ошибка\":\"Метод не поддерживается\"}");
                    await res.OutputStream.WriteAsync(buf);
                }
            }
            catch (Exception ex)
            {
                try
                {
                    res.StatusCode = 500;
                    statusCode = 500;
                    byte[] buf = Encoding.UTF8.GetBytes($"{{\"ошибка\":\"{ex.Message}\"}}");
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
                    string logBody = body.Length > 0 ? $"\n  Тело: {body}" : "";
                    AppendLog(
                        $"[{method}] {url} -> {statusCode}  ({elapsed:F1}мс)\n  Заголовки: {headers}{logBody}",
                        method);
                    UpdateStats();
                });
            }
        }

        // ══════════════════════════════════════════════════════════
        //  КЛИЕНТ
        // ══════════════════════════════════════════════════════════

        private async void BtnSend_Click(object sender, RoutedEventArgs e)
        {
            string url = TxtUrl.Text.Trim();
            if (string.IsNullOrEmpty(url))
            {
                MessageBox.Show("Введите URL-адрес.");
                return;
            }

            BtnSend.IsEnabled = false;
            TxtResponse.Text = "Отправка запроса...";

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

                try
                {
                    using var doc = JsonDocument.Parse(responseBody);
                    responseBody = JsonSerializer.Serialize(doc.RootElement,
                        new JsonSerializerOptions { WriteIndented = true });
                }
                catch { }

                TxtResponse.Text = $"Статус: {(int)response.StatusCode} {response.ReasonPhrase}\n\n{responseBody}";
                AppendLog($"[КЛИЕНТ] {method} {url} -> {(int)response.StatusCode}", method);
            }
            catch (Exception ex)
            {
                TxtResponse.Text = $"Ошибка: {ex.Message}";
                AppendLog($"[ОШИБКА КЛИЕНТА] {ex.Message}", "SYSTEM");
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
        //  ЛОГИ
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

            bool show = _currentFilter == "Все"
                || (_currentFilter == "GET" && method == "GET")
                || (_currentFilter == "POST" && method == "POST")
                || method == "SYSTEM";

            if (show)
            {
                TxtLogs.AppendText(entry.Text + "\n" + new string('-', 60) + "\n");
                TxtLogs.ScrollToEnd();
            }

            if (TxtLastRequest != null)
                TxtLastRequest.Text = $"Последний запрос: {DateTime.Now:HH:mm:ss}";
        }

        private void CmbFilter_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            _currentFilter = (CmbFilter.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Все";
            RefreshLogs();
        }

        private void RefreshLogs()
        {
            if (TxtLogs == null) return;
            TxtLogs.Clear();
            foreach (var entry in _allLogs)
            {
                if (_currentFilter == "Все"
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
                Filter = "Текстовые файлы|*.txt|Все файлы|*.*"
            };
            if (dlg.ShowDialog() == true)
            {
                File.WriteAllLines(dlg.FileName,
                    _allLogs.Select(l => l.Text),
                    Encoding.UTF8);
                MessageBox.Show($"Логи сохранены:\n{dlg.FileName}", "Сохранено",
                                MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }

        // ══════════════════════════════════════════════════════════
        //  СТАТИСТИКА И ТАЙМЕРЫ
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
            TxtAvgTime.Text = $"{avg:F0}мс";
            TxtMsgCount.Text = $"Сохранено сообщений: {_messages.Count}";
        }

        private void ChartTimer_Tick(object? sender, EventArgs e)
        {
            int count = Interlocked.Exchange(ref _requestsThisInterval, 0);
            _intervalBuckets.Enqueue(count);
            if (_intervalBuckets.Count > 15) _intervalBuckets.Dequeue();

            _chartValues.Clear();
            foreach (var v in _intervalBuckets) _chartValues.Add(v);
        }

        private void UptimeTimer_Tick(object? sender, EventArgs e)
        {
            if (_serverRunning && TxtUptime != null)
            {
                var span = DateTime.Now - _serverStartTime;
                TxtUptime.Text = $"Время работы: {span:hh\\:mm\\:ss}";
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
