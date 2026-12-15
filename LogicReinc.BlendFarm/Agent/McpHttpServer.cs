using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace LogicReinc.BlendFarm.Agent
{
    /// <summary>
    /// MCP "Streamable HTTP" endpoint on this computer only (loopback), at http://127.0.0.1:{port}/mcp.
    /// Listening on loopback needs no admin rights and no firewall rule, and nothing on the network can reach it.
    /// Requests from web pages (a foreign Origin or Host header) are refused, so a website can't drive the farm.
    /// Answers with plain JSON, except a tool call that asks for progress (a progressToken) from a client that accepts
    /// text/event-stream: that one gets a short server-sent-event stream with notifications/progress and then the result.
    /// </summary>
    public sealed class McpHttpServer : IDisposable
    {
        public const int MaxBodyBytes = 8 * 1024 * 1024;
        private const int MaxHeaderBytes = 64 * 1024;

        private readonly McpProtocol _protocol;
        private readonly List<TcpListener> _listeners = new List<TcpListener>();
        private CancellationTokenSource _cts;

        public int Port { get; private set; }
        public bool Running => _cts != null;
        public string Endpoint => $"http://127.0.0.1:{Port}/mcp";

        public McpHttpServer(McpProtocol protocol, int port)
        {
            _protocol = protocol ?? throw new ArgumentNullException(nameof(protocol));
            Port = port;
        }

        public void Start()
        {
            if (_cts != null)
                return;
            TcpListener v4 = new TcpListener(IPAddress.Loopback, Port);
            v4.Start();
            Port = ((IPEndPoint)v4.LocalEndpoint).Port;
            _listeners.Add(v4);
            //"localhost" resolves to ::1 first on some systems; listen there too when IPv6 is available
            try
            {
                if (Socket.OSSupportsIPv6)
                {
                    TcpListener v6 = new TcpListener(IPAddress.IPv6Loopback, Port);
                    v6.Start();
                    _listeners.Add(v6);
                }
            }
            catch (SocketException) { }

            _cts = new CancellationTokenSource();
            foreach (TcpListener listener in _listeners)
                _ = AcceptLoop(listener, _cts.Token);
        }

        public void Stop()
        {
            CancellationTokenSource cts = _cts;
            _cts = null;
            if (cts == null)
                return;
            cts.Cancel();
            foreach (TcpListener listener in _listeners)
            {
                try { listener.Stop(); } catch { }
            }
            _listeners.Clear();
            cts.Dispose();
        }

        public void Dispose() => Stop();

        private async Task AcceptLoop(TcpListener listener, CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync();
                }
                catch when (token.IsCancellationRequested)
                {
                    return;
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                catch (SocketException)
                {
                    continue;
                }
                _ = Task.Run(() => HandleConnection(client, token));
            }
        }

        private async Task HandleConnection(TcpClient client, CancellationToken token)
        {
            using (client)
            {
                try
                {
                    client.NoDelay = true;
                    NetworkStream stream = client.GetStream();
                    BufferedReader reader = new BufferedReader(stream);
                    while (!token.IsCancellationRequested)
                    {
                        HttpRequest request = await HttpRequest.Read(reader, token);
                        if (request == null)
                            return;
                        if (IsStreamingCall(request))
                        {
                            //The stream ends with the connection: the client opens a new one for the next request
                            await HandleStreaming(request, stream, token);
                            return;
                        }
                        HttpResponse response = await Handle(request, token);
                        bool keepAlive = request.KeepAlive && response.KeepAlive;
                        await response.Write(stream, keepAlive, token);
                        if (!keepAlive)
                            return;
                    }
                }
                catch (HttpFormatException ex)
                {
                    try { await HttpResponse.Plain(400, ex.Message).Write(client.GetStream(), false, token); } catch { }
                }
                catch (Exception)
                {
                    //Connection dropped or app shutting down
                }
            }
        }

        private bool IsStreamingCall(HttpRequest request)
        {
            if (request.Method != "POST" || !IsLocalHost(request.GetHeader("Host")))
                return false;
            string origin = request.GetHeader("Origin");
            if (!string.IsNullOrEmpty(origin) && !IsLocalOrigin(origin))
                return false;
            string path = request.Path;
            int query = path.IndexOf('?');
            if (query >= 0)
                path = path.Substring(0, query);
            path = path.TrimEnd('/');
            if (path != "/mcp" && path != "")
                return false;
            string accept = request.GetHeader("Accept") ?? "";
            if (accept.IndexOf("text/event-stream", StringComparison.OrdinalIgnoreCase) < 0)
                return false;
            return McpProtocol.WantsProgress(Encoding.UTF8.GetString(request.Body ?? Array.Empty<byte>()));
        }

        private async Task HandleStreaming(HttpRequest request, Stream stream, CancellationToken token)
        {
            string head = "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";
            byte[] headBytes = Encoding.ASCII.GetBytes(head);
            SemaphoreSlim writeLock = new SemaphoreSlim(1, 1);
            async Task WriteEvent(string json)
            {
                byte[] data = Encoding.UTF8.GetBytes("event: message\ndata: " + json.Replace("\r", "").Replace("\n", "") + "\n\n");
                await writeLock.WaitAsync(token);
                try
                {
                    await stream.WriteAsync(data, 0, data.Length, token);
                    await stream.FlushAsync(token);
                }
                finally
                {
                    writeLock.Release();
                }
            }

            await stream.WriteAsync(headBytes, 0, headBytes.Length, token);
            await stream.FlushAsync(token);
            string body = Encoding.UTF8.GetString(request.Body ?? Array.Empty<byte>());
            string reply = await _protocol.HandleAsync(body, token, WriteEvent);
            if (reply != null)
                await WriteEvent(reply);
        }

        private async Task<HttpResponse> Handle(HttpRequest request, CancellationToken token)
        {
            if (!IsLocalHost(request.GetHeader("Host")))
                return HttpResponse.Plain(403, "Forbidden host");
            string origin = request.GetHeader("Origin");
            if (!string.IsNullOrEmpty(origin) && !IsLocalOrigin(origin))
                return HttpResponse.Plain(403, "Forbidden origin");

            string path = request.Path;
            int query = path.IndexOf('?');
            if (query >= 0)
                path = path.Substring(0, query);
            path = path.TrimEnd('/');

            if (path == "/health" && request.Method == "GET")
                return HttpResponse.Json(200, "{\"ok\":true,\"server\":\"blendfarm\"}");

            if (path != "/mcp" && path != "")
                return HttpResponse.Plain(404, "Not found. The MCP endpoint is /mcp");

            if (request.Method == "GET" || request.Method == "DELETE")
                return HttpResponse.Plain(405, "Use POST", ("Allow", "POST"));
            if (request.Method != "POST")
                return HttpResponse.Plain(405, "Method not allowed", ("Allow", "POST"));

            string body = Encoding.UTF8.GetString(request.Body ?? Array.Empty<byte>());
            string reply = await _protocol.HandleAsync(body, token);
            if (reply == null)
                return new HttpResponse(202, null, null);
            return HttpResponse.Json(200, reply);
        }

        public static bool IsLocalHost(string host)
        {
            if (string.IsNullOrWhiteSpace(host))
                return true; //HTTP/1.0 clients may leave it out; the socket is loopback-only anyway
            host = host.Trim();
            string name;
            if (host.StartsWith("["))
            {
                int end = host.IndexOf(']');
                name = end > 0 ? host.Substring(1, end - 1) : host;
            }
            else
            {
                int colon = host.LastIndexOf(':');
                name = colon >= 0 ? host.Substring(0, colon) : host;
            }
            name = name.ToLowerInvariant();
            return name == "localhost" || name == "127.0.0.1" || name == "::1";
        }

        public static bool IsLocalOrigin(string origin)
        {
            if (!Uri.TryCreate(origin, UriKind.Absolute, out Uri uri))
                return false;
            if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
                return false;
            string host = uri.Host.Trim('[', ']').ToLowerInvariant();
            return host == "localhost" || host == "127.0.0.1" || host == "::1";
        }

        #region Minimal HTTP/1.1

        public class HttpFormatException : Exception
        {
            public HttpFormatException(string message) : base(message) { }
        }

        private sealed class BufferedReader
        {
            private readonly Stream _stream;
            private readonly byte[] _buffer = new byte[16 * 1024];
            private int _offset;
            private int _count;

            public BufferedReader(Stream stream) { _stream = stream; }

            private async Task<bool> Fill(CancellationToken token)
            {
                _offset = 0;
                _count = await _stream.ReadAsync(_buffer, 0, _buffer.Length, token);
                return _count > 0;
            }

            /// <summary>Reads one line without its CRLF, or null at the end of the stream</summary>
            public async Task<string> ReadLine(int maxBytes, CancellationToken token)
            {
                MemoryStream line = new MemoryStream();
                while (true)
                {
                    if (_count == 0 && !await Fill(token))
                        return line.Length == 0 ? null : Encoding.ASCII.GetString(line.ToArray());
                    int newline = Array.IndexOf(_buffer, (byte)'\n', _offset, _count);
                    int take = newline >= 0 ? newline - _offset + 1 : _count;
                    line.Write(_buffer, _offset, take);
                    _offset += take;
                    _count -= take;
                    if (line.Length > maxBytes)
                        throw new HttpFormatException("Header too large");
                    if (newline >= 0)
                    {
                        string text = Encoding.ASCII.GetString(line.ToArray());
                        return text.TrimEnd('\r', '\n');
                    }
                }
            }

            public async Task ReadExactly(byte[] target, int offset, int length, CancellationToken token)
            {
                while (length > 0)
                {
                    if (_count == 0 && !await Fill(token))
                        throw new HttpFormatException("Body ended early");
                    int take = Math.Min(length, _count);
                    Buffer.BlockCopy(_buffer, _offset, target, offset, take);
                    _offset += take;
                    _count -= take;
                    offset += take;
                    length -= take;
                }
            }
        }

        private sealed class HttpRequest
        {
            public string Method { get; private set; }
            public string Path { get; private set; }
            public string Version { get; private set; }
            public Dictionary<string, string> Headers { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public byte[] Body { get; private set; }

            public string GetHeader(string name) => Headers.TryGetValue(name, out string value) ? value : null;

            public bool KeepAlive
            {
                get
                {
                    string connection = GetHeader("Connection") ?? "";
                    if (Version == "HTTP/1.0")
                        return connection.IndexOf("keep-alive", StringComparison.OrdinalIgnoreCase) >= 0;
                    return connection.IndexOf("close", StringComparison.OrdinalIgnoreCase) < 0;
                }
            }

            public static async Task<HttpRequest> Read(BufferedReader reader, CancellationToken token)
            {
                string requestLine = await reader.ReadLine(MaxHeaderBytes, token);
                while (requestLine != null && requestLine.Length == 0)
                    requestLine = await reader.ReadLine(MaxHeaderBytes, token); //tolerate stray CRLF between requests
                if (requestLine == null)
                    return null;

                string[] parts = requestLine.Split(' ');
                if (parts.Length != 3 || !parts[2].StartsWith("HTTP/"))
                    throw new HttpFormatException("Bad request line");
                HttpRequest request = new HttpRequest { Method = parts[0].ToUpperInvariant(), Path = parts[1], Version = parts[2] };

                int headerBytes = 0;
                while (true)
                {
                    string line = await reader.ReadLine(MaxHeaderBytes, token);
                    if (line == null)
                        throw new HttpFormatException("Headers ended early");
                    if (line.Length == 0)
                        break;
                    headerBytes += line.Length;
                    if (headerBytes > MaxHeaderBytes)
                        throw new HttpFormatException("Headers too large");
                    int colon = line.IndexOf(':');
                    if (colon <= 0)
                        throw new HttpFormatException("Bad header");
                    string name = line.Substring(0, colon).Trim();
                    string value = line.Substring(colon + 1).Trim();
                    request.Headers[name] = request.Headers.TryGetValue(name, out string existing) ? existing + ", " + value : value;
                }

                string transferEncoding = request.GetHeader("Transfer-Encoding");
                if (!string.IsNullOrEmpty(transferEncoding) && transferEncoding.IndexOf("chunked", StringComparison.OrdinalIgnoreCase) >= 0)
                    request.Body = await ReadChunked(reader, token);
                else if (long.TryParse(request.GetHeader("Content-Length"), out long length) && length > 0)
                {
                    if (length > MaxBodyBytes)
                        throw new HttpFormatException("Body too large");
                    request.Body = new byte[length];
                    await reader.ReadExactly(request.Body, 0, (int)length, token);
                }
                else
                    request.Body = Array.Empty<byte>();
                return request;
            }

            private static async Task<byte[]> ReadChunked(BufferedReader reader, CancellationToken token)
            {
                MemoryStream body = new MemoryStream();
                while (true)
                {
                    string sizeLine = await reader.ReadLine(1024, token);
                    if (sizeLine == null)
                        throw new HttpFormatException("Chunked body ended early");
                    int semicolon = sizeLine.IndexOf(';');
                    if (semicolon >= 0)
                        sizeLine = sizeLine.Substring(0, semicolon);
                    if (!int.TryParse(sizeLine.Trim(), System.Globalization.NumberStyles.HexNumber, null, out int size) || size < 0)
                        throw new HttpFormatException("Bad chunk size");
                    if (size == 0)
                    {
                        //Trailers until the empty line
                        string trailer;
                        do
                        {
                            trailer = await reader.ReadLine(MaxHeaderBytes, token);
                        } while (!string.IsNullOrEmpty(trailer));
                        return body.ToArray();
                    }
                    if (body.Length + size > MaxBodyBytes)
                        throw new HttpFormatException("Body too large");
                    byte[] chunk = new byte[size];
                    await reader.ReadExactly(chunk, 0, size, token);
                    body.Write(chunk, 0, size);
                    await reader.ReadLine(16, token); //CRLF after the chunk
                }
            }
        }

        private sealed class HttpResponse
        {
            private readonly int _status;
            private readonly string _contentType;
            private readonly byte[] _body;
            private readonly List<(string, string)> _headers = new List<(string, string)>();
            public bool KeepAlive { get; set; } = true;

            public HttpResponse(int status, string contentType, byte[] body)
            {
                _status = status;
                _contentType = contentType;
                _body = body;
            }

            public static HttpResponse Json(int status, string json) => new HttpResponse(status, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(json));
            public static HttpResponse Plain(int status, string text, params (string, string)[] headers)
            {
                HttpResponse response = new HttpResponse(status, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(text));
                response._headers.AddRange(headers);
                return response;
            }

            public async Task Write(Stream stream, bool keepAlive, CancellationToken token)
            {
                StringBuilder head = new StringBuilder();
                head.Append("HTTP/1.1 ").Append(_status).Append(' ').Append(Reason(_status)).Append("\r\n");
                if (_contentType != null)
                    head.Append("Content-Type: ").Append(_contentType).Append("\r\n");
                head.Append("Content-Length: ").Append(_body?.Length ?? 0).Append("\r\n");
                head.Append("Cache-Control: no-store\r\n");
                head.Append("Connection: ").Append(keepAlive ? "keep-alive" : "close").Append("\r\n");
                foreach ((string name, string value) in _headers)
                    head.Append(name).Append(": ").Append(value).Append("\r\n");
                head.Append("\r\n");
                byte[] headBytes = Encoding.ASCII.GetBytes(head.ToString());
                await stream.WriteAsync(headBytes, 0, headBytes.Length, token);
                if (_body != null && _body.Length > 0)
                    await stream.WriteAsync(_body, 0, _body.Length, token);
                await stream.FlushAsync(token);
            }

            private static string Reason(int status)
            {
                switch (status)
                {
                    case 200: return "OK";
                    case 202: return "Accepted";
                    case 400: return "Bad Request";
                    case 403: return "Forbidden";
                    case 404: return "Not Found";
                    case 405: return "Method Not Allowed";
                    default: return "Status";
                }
            }
        }

        #endregion
    }
}
