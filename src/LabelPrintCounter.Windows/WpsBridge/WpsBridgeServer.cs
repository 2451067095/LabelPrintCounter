using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using LabelPrintCounter.Windows.Office;

namespace LabelPrintCounter.Windows.WpsBridge;

/// <summary>
/// 只监听本机回环地址的轻量 HTTP 服务，接收 WPS 加载项上报的活动工作簿/工作表，
/// 写入 <see cref="OfficeContextTracker"/> 的采样历史，供标签模板匹配使用。
/// 不暴露到局域网，不需要管理员权限或 URL ACL。
/// </summary>
public sealed class WpsBridgeServer : IDisposable
{
    public const int DefaultPort = 52731;
    private const int PortAttempts = 10;
    private const int MaxHeaderBytes = 8 * 1024;
    private const int MaxBodyBytes = 32 * 1024;
    private static readonly byte[] TransparentGif = Convert.FromBase64String(
        "R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7");
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly OfficeContextTracker _tracker;
    private readonly object _gate = new();
    private TcpListener? _listener;
    private CancellationTokenSource? _cancellation;
    private Task? _acceptTask;
    private bool _disposed;
    private int _contextsReceived;
    private DateTime? _lastContextAtUtc;
    private string _lastWorkbookName = string.Empty;
    private string _lastSheetName = string.Empty;
    private string _lastError = string.Empty;

    public WpsBridgeServer(OfficeContextTracker tracker)
    {
        _tracker = tracker ?? throw new ArgumentNullException(nameof(tracker));
    }

    public int Port { get; private set; }

    public void Start(int preferredPort = DefaultPort)
    {
        lock (_gate)
        {
            if (_listener is not null)
            {
                return;
            }

            ObjectDisposedException.ThrowIf(_disposed, this);
        }

        TcpListener? listener = null;
        var boundPort = 0;
        SocketException? lastSocketError = null;
        for (var attempt = 0; attempt < PortAttempts; attempt++)
        {
            var candidate = preferredPort + attempt;
            if (candidate > IPEndPoint.MaxPort)
            {
                break;
            }

            var probe = new TcpListener(IPAddress.Loopback, candidate);
            try
            {
                probe.Start();
                listener = probe;
                boundPort = candidate;
                break;
            }
            catch (SocketException ex)
            {
                lastSocketError = ex;
                probe.Stop();
            }
        }

        if (listener is null)
        {
            throw new InvalidOperationException(
                $"WPS 桥接端口 {preferredPort}-{preferredPort + PortAttempts - 1} 均被占用" +
                (lastSocketError is null ? "。" : $"（{lastSocketError.Message}）。"));
        }

        var cancellation = new CancellationTokenSource();
        lock (_gate)
        {
            _listener = listener;
            _cancellation = cancellation;
            Port = boundPort;
            _acceptTask = Task.Run(() => AcceptLoopAsync(listener, cancellation.Token), CancellationToken.None);
        }
    }

    public WpsBridgeServerStatus GetStatus()
    {
        lock (_gate)
        {
            return new WpsBridgeServerStatus(
                IsRunning: _listener is not null,
                Port: Port,
                ContextsReceived: _contextsReceived,
                LastContextAtUtc: _lastContextAtUtc,
                LastWorkbookName: _lastWorkbookName,
                LastSheetName: _lastSheetName,
                LastError: _lastError);
        }
    }

    public void Dispose()
    {
        TcpListener? listener;
        CancellationTokenSource? cancellation;
        Task? acceptTask;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            listener = _listener;
            cancellation = _cancellation;
            acceptTask = _acceptTask;
            _listener = null;
            _cancellation = null;
            _acceptTask = null;
        }

        try
        {
            cancellation?.Cancel();
        }
        catch
        {
        }

        try
        {
            listener?.Stop();
        }
        catch
        {
        }

        if (acceptTask is not null)
        {
            try
            {
                acceptTask.Wait(TimeSpan.FromMilliseconds(1500));
            }
            catch
            {
            }
        }

        cancellation?.Dispose();
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                continue;
            }

            _ = Task.Run(() => HandleClientAsync(client, cancellationToken), CancellationToken.None);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken cancellationToken)
    {
        using var ownedClient = client;
        try
        {
            ownedClient.ReceiveTimeout = 2000;
            ownedClient.SendTimeout = 2000;
            using var stream = ownedClient.GetStream();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            var token = timeout.Token;

            var request = await ReadRequestAsync(stream, token).ConfigureAwait(false);
            if (request is null)
            {
                return;
            }

            if (!IsAllowedOrigin(request.Origin))
            {
                // 只接受本机/WPS 加载项来源；阻止外部网页用简单 POST 伪造当前工作簿/工作表。
                await WriteResponseAsync(stream, 403, "Forbidden", "forbidden origin", token).ConfigureAwait(false);
                return;
            }

            if (request.Method == "OPTIONS")
            {
                await WriteResponseAsync(stream, 204, "No Content", null, token, request.Origin).ConfigureAwait(false);
                return;
            }

            if (!string.Equals(request.Path, "/office-context", StringComparison.OrdinalIgnoreCase))
            {
                await WriteResponseAsync(stream, 404, "Not Found", "not found", token, request.Origin).ConfigureAwait(false);
                return;
            }

            if (request.Method == "GET")
            {
                var query = ParseQuery(request.Query);
                var accepted = ProcessContext(
                    query.GetValueOrDefault("bridgeId"),
                    query.GetValueOrDefault("workbookName"),
                    query.GetValueOrDefault("workbookFullName"),
                    query.GetValueOrDefault("sheetName"),
                    ParseSelectedSheets(query.GetValueOrDefault("selectedSheets")));
                if (!accepted)
                {
                    await WriteResponseAsync(stream, 400, "Bad Request", "invalid context", token, request.Origin).ConfigureAwait(false);
                    return;
                }

                await WriteBytesResponseAsync(stream, 200, "OK", "image/gif", TransparentGif, token, request.Origin).ConfigureAwait(false);
                return;
            }

            if (request.Method != "POST")
            {
                await WriteResponseAsync(stream, 405, "Method Not Allowed", "method not allowed", token, request.Origin).ConfigureAwait(false);
                return;
            }

            WpsBridgeContextMessage? message;
            try
            {
                message = JsonSerializer.Deserialize<WpsBridgeContextMessage>(request.Body, JsonOptions);
            }
            catch (JsonException)
            {
                await WriteResponseAsync(stream, 400, "Bad Request", "invalid json", token, request.Origin).ConfigureAwait(false);
                return;
            }

            if (message is null)
            {
                await WriteResponseAsync(stream, 403, "Forbidden", "invalid bridge", token, request.Origin).ConfigureAwait(false);
                return;
            }

            if (!ProcessContext(
                    message.BridgeId,
                    message.WorkbookName,
                    message.WorkbookFullName,
                    message.SheetName,
                    message.SelectedSheets))
            {
                await WriteResponseAsync(stream, 400, "Bad Request", "empty context", token, request.Origin).ConfigureAwait(false);
                return;
            }

            await WriteResponseAsync(stream, 204, "No Content", null, token, request.Origin).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                _lastError = ex.Message;
            }
        }
    }

    private static string Normalize(string? value)
    {
        var trimmed = (value ?? string.Empty).Trim();
        return trimmed.Length <= 512 ? trimmed : trimmed[..512];
    }

    private bool ProcessContext(
        string? bridgeId,
        string? workbookNameValue,
        string? fullNameValue,
        string? sheetNameValue,
        IReadOnlyList<string>? selectedSheetNames = null)
    {
        if (!string.IsNullOrWhiteSpace(bridgeId)
            && !string.Equals(bridgeId, WpsAddinInstaller.BridgeId, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var workbookName = Normalize(workbookNameValue);
        var sheetName = Normalize(sheetNameValue);
        var fullName = Normalize(fullNameValue);
        if (workbookName.Length == 0 || sheetName.Length == 0)
        {
            return false;
        }

        if (fullName.Length == 0)
        {
            fullName = workbookName;
        }

        var observedAt = DateTime.UtcNow;
        // 多选子表一起打印时按选择顺序记录；仅单表时保持 null，让匹配器退化为活动表。
        var selected = (selectedSheetNames ?? Array.Empty<string>())
            .Select(Normalize)
            .Where(name => name.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (selected.Count > 1 && (selected.Count != selectedSheetNames?.Count || selected.Count > 256 ||
                                   !selected.Contains(sheetName, StringComparer.OrdinalIgnoreCase)))
        {
            selected.Clear();
        }

        var selectedInfos = selected.Count > 1
            ? selected.Select(name => new OfficeSheetInfo(name, 0)).ToArray()
            : null;
        _tracker.RecordExternalContext(new OfficeContextSnapshot(
            observedAt,
            workbookName,
            fullName,
            sheetName,
            "WPS-Bridge",
            selectedInfos));

        lock (_gate)
        {
            _lastContextAtUtc = observedAt;
            _lastWorkbookName = workbookName;
            _lastSheetName = sheetName;
            _lastError = string.Empty;
            _contextsReceived++;
        }

        return true;
    }

    private static IReadOnlyList<string>? ParseSelectedSheets(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        try
        {
            var names = JsonSerializer.Deserialize<string[]>(value);
            return names is { Length: > 1 } ? names : null;
        }
        catch
        {
            return null;
        }
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(query))
        {
            return result;
        }

        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = pair.IndexOf('=', StringComparison.Ordinal);
            var key = separator >= 0 ? pair[..separator] : pair;
            var value = separator >= 0 ? pair[(separator + 1)..] : string.Empty;
            try
            {
                result[Uri.UnescapeDataString(key.Replace('+', ' '))] =
                    Uri.UnescapeDataString(value.Replace('+', ' '));
            }
            catch
            {
                // 忽略格式错误的查询参数。
            }
        }

        return result;
    }

    private static async Task<BridgeHttpRequest?> ReadRequestAsync(Stream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[MaxHeaderBytes];
        var total = 0;
        var headerEnd = -1;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), cancellationToken)
                .ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }

            total += read;
            headerEnd = FindHeaderEnd(buffer, total);
            if (headerEnd >= 0)
            {
                break;
            }
        }

        if (headerEnd < 0)
        {
            return null;
        }

        var headerText = Encoding.ASCII.GetString(buffer, 0, headerEnd);
        var lines = headerText.Split("\r\n", StringSplitOptions.None);
        if (lines.Length == 0)
        {
            return null;
        }

        var requestLine = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (requestLine.Length < 2)
        {
            return null;
        }

        var method = requestLine[0].ToUpperInvariant();
        var path = requestLine[1];
        var query = string.Empty;
        var queryIndex = path.IndexOf('?', StringComparison.Ordinal);
        if (queryIndex >= 0)
        {
            query = path[(queryIndex + 1)..];
            path = path[..queryIndex];
        }

        var contentLength = 0;
        string? origin = null;
        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i];
            var colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0)
            {
                continue;
            }

            var name = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();
            if (string.Equals(name, "Origin", StringComparison.OrdinalIgnoreCase))
            {
                origin = value;
                continue;
            }

            if (!string.Equals(name, "Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!int.TryParse(value, out contentLength) || contentLength < 0 || contentLength > MaxBodyBytes)
            {
                return null;
            }
        }

        var bodyOffset = headerEnd + 4;
        var availableBody = total - bodyOffset;
        var bodyBytes = new byte[contentLength];
        if (availableBody > 0 && contentLength > 0)
        {
            var copy = Math.Min(availableBody, contentLength);
            Array.Copy(buffer, bodyOffset, bodyBytes, 0, copy);
        }

        var received = Math.Min(Math.Max(availableBody, 0), contentLength);
        while (received < contentLength)
        {
            var read = await stream.ReadAsync(bodyBytes.AsMemory(received, contentLength - received), cancellationToken)
                .ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }

            received += read;
        }

        var body = Encoding.UTF8.GetString(bodyBytes, 0, received);
        return new BridgeHttpRequest(method, path, query, body, origin);
    }

    private static int FindHeaderEnd(byte[] buffer, int count)
    {
        for (var i = 0; i <= count - 4; i++)
        {
            if (buffer[i] == 13 && buffer[i + 1] == 10 && buffer[i + 2] == 13 && buffer[i + 3] == 10)
            {
                return i;
            }
        }

        return -1;
    }

    private static async Task WriteResponseAsync(
        Stream stream,
        int statusCode,
        string reason,
        string? body,
        CancellationToken cancellationToken,
        string? origin = null)
    {
        await WriteBytesResponseAsync(
            stream,
            statusCode,
            reason,
            body is null ? null : "text/plain; charset=utf-8",
            body is null ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(body),
            cancellationToken,
            origin).ConfigureAwait(false);
    }

    private static async Task WriteBytesResponseAsync(
        Stream stream,
        int statusCode,
        string reason,
        string? contentType,
        byte[] bodyBytes,
        CancellationToken cancellationToken,
        string? origin = null)
    {
        var headers = new StringBuilder();
        headers.Append("HTTP/1.1 ").Append(statusCode).Append(' ').Append(reason).Append("\r\n");
        if (!string.IsNullOrEmpty(origin))
        {
            // 只回显已验证的本机/WPS 来源，不再使用通配符；外部网页无法读取响应或通过预检。
            headers.Append("Access-Control-Allow-Origin: ").Append(origin).Append("\r\n");
            headers.Append("Vary: Origin\r\n");
            headers.Append("Access-Control-Allow-Methods: GET, POST, OPTIONS\r\n");
            headers.Append("Access-Control-Allow-Headers: Content-Type, X-LPC-Bridge\r\n");
            headers.Append("Access-Control-Allow-Private-Network: true\r\n");
        }

        headers.Append("Cache-Control: no-store\r\n");
        if (!string.IsNullOrWhiteSpace(contentType))
        {
            headers.Append("Content-Type: ").Append(contentType).Append("\r\n");
        }

        headers.Append("Content-Length: ").Append(bodyBytes.Length).Append("\r\n");
        headers.Append("Connection: close\r\n\r\n");
        var headerBytes = Encoding.ASCII.GetBytes(headers.ToString());
        await stream.WriteAsync(headerBytes, cancellationToken).ConfigureAwait(false);
        if (bodyBytes.Length > 0)
        {
            await stream.WriteAsync(bodyBytes, cancellationToken).ConfigureAwait(false);
        }
    }

    private static bool IsAllowedOrigin(string? origin)
    {
        if (string.IsNullOrWhiteSpace(origin))
        {
            return true; // 非浏览器（本机程序/测试）不发送 Origin。
        }

        if (string.Equals(origin, "null", StringComparison.OrdinalIgnoreCase))
        {
            return true; // file:// 或沙箱 iframe 的 WPS 加载项。
        }

        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (uri.Scheme.Equals("file", StringComparison.OrdinalIgnoreCase) ||
            uri.Scheme.Equals("wps", StringComparison.OrdinalIgnoreCase) ||
            uri.Scheme.Equals("kso", StringComparison.OrdinalIgnoreCase) ||
            uri.Scheme.Equals("kingsoft", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if ((uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) ||
             uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)) && uri.IsLoopback)
        {
            return true;
        }

        // WPS 在线/本地加载项常用域；仍拒绝任意第三方网页来源。
        var host = uri.Host;
        return host.Equals("wps.cn", StringComparison.OrdinalIgnoreCase) ||
               host.EndsWith(".wps.cn", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("wps.com", StringComparison.OrdinalIgnoreCase) ||
               host.EndsWith(".wps.com", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("kingsoft.com", StringComparison.OrdinalIgnoreCase) ||
               host.EndsWith(".kingsoft.com", StringComparison.OrdinalIgnoreCase);
    }

    private sealed record BridgeHttpRequest(string Method, string Path, string Query, string Body, string? Origin);
}
