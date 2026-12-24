// remote-bridge/pc-listener/FoliaRemoteListener.cs
// Small LAN listener for the phone module. Receives signed commands and drives the
// Folia page in Chrome through the local DevTools port.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace FoliaRemoteListener
{
    public class Config
    {
        public string ListenAddress { get; set; }
        public int Port { get; set; }
        public string[] AllowedIps { get; set; }
        public string Secret { get; set; }
        public int ChromeDebugPort { get; set; }
        public string FoliaUrl { get; set; }
        public string ChromePath { get; set; }
        public string ChromeProfileDir { get; set; }
        public string LogFile { get; set; }
    }

    public class Command
    {
        public long Id;
        public string Action;
        public string Query;
    }

    static class CommandQueue
    {
        static readonly object _lock = new object();
        static readonly List<Command> _items = new List<Command>();
        static long _nextId = 0;

        public static Command Add(string action, string query)
        {
            lock (_lock)
            {
                _nextId++;
                Command command = new Command();
                command.Id = _nextId;
                command.Action = action;
                command.Query = query;
                _items.Add(command);
                while (_items.Count > 32) _items.RemoveAt(0);
                return command;
            }
        }

        public static long LatestId
        {
            get { lock (_lock) { return _nextId; } }
        }

        public static void GetNext(long since, out long latestId, out Command command)
        {
            lock (_lock)
            {
                latestId = _nextId;
                command = null;
                // since < 0 is the page's first poll: report the current id without replaying old commands.
                // since > latestId means the listener restarted; let the page resync without replaying.
                if (since < 0 || since > latestId) return;
                foreach (Command item in _items)
                {
                    if (item.Id > since)
                    {
                        command = item;
                        return;
                    }
                }
            }
        }
    }

    static class WebSocketHub
    {
        class Connection
        {
            readonly NetworkStream _stream;
            readonly object _sendLock = new object();

            public Connection(NetworkStream stream)
            {
                _stream = stream;
            }

            public bool SendText(string text)
            {
                return SendFrame(0x81, Encoding.UTF8.GetBytes(text));
            }

            public bool SendFrame(byte firstByte, byte[] payload)
            {
                lock (_sendLock)
                {
                    try
                    {
                        MemoryStream ms = new MemoryStream();
                        ms.WriteByte(firstByte);
                        int length = payload.Length;
                        if (length <= 125)
                        {
                            ms.WriteByte((byte)length);
                        }
                        else if (length <= 65535)
                        {
                            ms.WriteByte(126);
                            ms.WriteByte((byte)(length >> 8));
                            ms.WriteByte((byte)(length & 0xff));
                        }
                        else
                        {
                            ms.WriteByte(127);
                            for (int i = 7; i >= 0; i--) ms.WriteByte((byte)(((long)length >> (8 * i)) & 0xff));
                        }
                        ms.Write(payload, 0, payload.Length);
                        byte[] data = ms.ToArray();
                        _stream.Write(data, 0, data.Length);
                        _stream.Flush();
                        return true;
                    }
                    catch
                    {
                        return false;
                    }
                }
            }
        }

        static readonly object _lock = new object();
        static readonly List<Connection> _clients = new List<Connection>();

        public static void Accept(TcpClient client, NetworkStream stream, string key)
        {
            string accept;
            using (SHA1 sha = SHA1.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"));
                accept = Convert.ToBase64String(hash);
            }
            string handshake = "HTTP/1.1 101 Switching Protocols\r\n"
                + "Upgrade: websocket\r\n"
                + "Connection: Upgrade\r\n"
                + "Sec-WebSocket-Accept: " + accept + "\r\n\r\n";
            byte[] handshakeBytes = Encoding.ASCII.GetBytes(handshake);
            stream.Write(handshakeBytes, 0, handshakeBytes.Length);
            stream.Flush();

            Connection connection = new Connection(stream);
            lock (_lock)
            {
                _clients.Add(connection);
                connection.SendText("{\"type\":\"sync\",\"latestId\":" + CommandQueue.LatestId + "}");
            }
            Program.Log("browser websocket connected");

            try
            {
                while (true)
                {
                    byte opcode;
                    byte[] payload;
                    if (!ReadFrame(stream, out opcode, out payload)) break;
                    if (opcode == 0x8)
                    {
                        connection.SendFrame(0x88, new byte[0]);
                        break;
                    }
                    if (opcode == 0x9)
                    {
                        connection.SendFrame(0x8A, payload);
                    }
                }
            }
            catch
            {
            }
            finally
            {
                lock (_lock) { _clients.Remove(connection); }
                Program.Log("browser websocket closed");
            }
        }

        public static void Broadcast(Command command)
        {
            string json = "{\"type\":\"command\",\"id\":" + command.Id
                + ",\"action\":\"" + Escape(command.Action) + "\""
                + ",\"query\":" + (command.Query == null ? "null" : "\"" + Escape(command.Query) + "\"")
                + "}";
            lock (_lock)
            {
                List<Connection> dead = new List<Connection>();
                foreach (Connection client in _clients)
                {
                    if (!client.SendText(json)) dead.Add(client);
                }
                foreach (Connection client in dead) _clients.Remove(client);
            }
        }

        static string Escape(string text)
        {
            if (text == null) return "";
            return text.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", " ").Replace("\n", " ");
        }

        static bool ReadFrame(NetworkStream stream, out byte opcode, out byte[] payload)
        {
            opcode = 0;
            payload = null;
            int b1 = stream.ReadByte();
            if (b1 < 0) return false;
            int b2 = stream.ReadByte();
            if (b2 < 0) return false;
            opcode = (byte)(b1 & 0x0f);
            bool masked = (b2 & 0x80) != 0;
            long length = b2 & 0x7f;
            if (length == 126)
            {
                byte[] ext = ReadBytes(stream, 2);
                if (ext == null) return false;
                length = ((long)ext[0] << 8) | ext[1];
            }
            else if (length == 127)
            {
                byte[] ext = ReadBytes(stream, 8);
                if (ext == null) return false;
                length = 0;
                for (int i = 0; i < 8; i++) length = (length << 8) | ext[i];
            }
            if (length < 0 || length > 1048576) return false;
            byte[] mask = null;
            if (masked)
            {
                mask = ReadBytes(stream, 4);
                if (mask == null) return false;
            }
            byte[] data = ReadBytes(stream, (int)length);
            if (data == null) return false;
            if (masked)
            {
                for (int i = 0; i < data.Length; i++) data[i] = (byte)(data[i] ^ mask[i % 4]);
            }
            payload = data;
            return true;
        }

        static byte[] ReadBytes(NetworkStream stream, int count)
        {
            byte[] data = new byte[count];
            int offset = 0;
            while (offset < count)
            {
                int read = stream.Read(data, offset, count - offset);
                if (read <= 0) return null;
                offset += read;
            }
            return data;
        }
    }

    static class Program
    {
        static Config _config;
        static readonly object _logLock = new object();
        static readonly object _nonceLock = new object();
        static readonly Dictionary<string, long> _nonces = new Dictionary<string, long>();
        static readonly JavaScriptSerializer _json = new JavaScriptSerializer();

        static void Main(string[] args)
        {
            try
            {
                string configPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "config.json");
                for (int i = 0; i < args.Length - 1; i++)
                {
                    if (args[i] == "--config") configPath = args[i + 1];
                }
                _config = _json.Deserialize<Config>(File.ReadAllText(configPath, Encoding.UTF8));
                if (_config == null) throw new Exception("config.json is empty");
                if (string.IsNullOrEmpty(_config.Secret)) throw new Exception("secret is empty in config.json");
                ExpandConfigPaths();
                Log("listener starting: " + _config.ListenAddress + ":" + _config.Port + " chrome=" + _config.ChromeDebugPort);
                RunServer();
            }
            catch (Exception ex)
            {
                Log("fatal: " + ex);
            }
        }

        static void ExpandConfigPaths()
        {
            Environment.SpecialFolder folder = Environment.SpecialFolder.LocalApplicationData;
            string env = Environment.GetEnvironmentVariable("LOCALAPPDATA");
            string baseDir = Path.GetDirectoryName(typeof(Program).Assembly.Location);
            if (_config.ChromeProfileDir == null) _config.ChromeProfileDir = "%LOCALAPPDATA%\\FoliaRemoteChrome";
            if (_config.ChromeProfileDir.StartsWith("%LOCALAPPDATA%"))
            {
                _config.ChromeProfileDir = (env ?? Environment.GetFolderPath(folder)) + _config.ChromeProfileDir.Substring("%LOCALAPPDATA%".Length);
            }
            if (_config.LogFile == null) _config.LogFile = "logs\\listener.log";
            if (!Path.IsPathRooted(_config.LogFile)) _config.LogFile = Path.Combine(baseDir, _config.LogFile);
            if (!Path.IsPathRooted(_config.ChromeProfileDir)) _config.ChromeProfileDir = Path.Combine(baseDir, _config.ChromeProfileDir);
        }

        static void RunServer()
        {
            IPAddress bindAddress = IPAddress.Parse(_config.ListenAddress);
            TcpListener listener = new TcpListener(bindAddress, _config.Port);
            listener.Start();
            Log("listening on " + bindAddress + ":" + _config.Port);
            while (true)
            {
                try
                {
                    TcpClient client = listener.AcceptTcpClient();
                    Thread thread = new Thread(delegate() { HandleClient(client); });
                    thread.IsBackground = true;
                    thread.Start();
                }
                catch (Exception ex)
                {
                    Log("accept error: " + ex.Message);
                    Thread.Sleep(200);
                }
            }
        }

        static void HandleClient(TcpClient client)
        {
            try
            {
                client.ReceiveTimeout = 5000;
                client.SendTimeout = 5000;
                using (client)
                {
                    NetworkStream stream = client.GetStream();
                    string remoteIp = ((IPEndPoint)client.Client.RemoteEndPoint).Address.ToString();
                    if (remoteIp.StartsWith("::ffff:")) remoteIp = remoteIp.Substring(7);

                    RequestData request = ReadRequest(stream);
                    if (request == null)
                    {
                        WriteResponse(stream, 400, "Bad Request", "{\"ok\":false,\"error\":\"bad_request\"}");
                        return;
                    }

                    if (!IsAllowedIp(remoteIp))
                    {
                        Log("denied ip " + remoteIp);
                        WriteResponse(stream, 403, "Forbidden", "{\"ok\":false,\"error\":\"forbidden_ip\"}");
                        return;
                    }

                    if (request.Method == "GET" && request.Path == "/health")
                    {
                        WriteResponse(stream, 200, "OK", "{\"ok\":true,\"service\":\"folia-remote\",\"version\":1}");
                        return;
                    }

                    if (request.Method == "GET" && request.Path == "/ws" && request.Headers.ContainsKey("sec-websocket-key"))
                    {
                        if (remoteIp != "127.0.0.1" && remoteIp != "::1")
                        {
                            WriteResponse(stream, 403, "Forbidden", "{\"ok\":false,\"error\":\"loopback_only\"}");
                            return;
                        }
                        WebSocketHub.Accept(client, stream, request.Headers["sec-websocket-key"]);
                        return;
                    }

                    if (request.Method == "OPTIONS" && request.Path == "/browser/next")
                    {
                        WriteCorsResponse(stream, 204, "No Content", "");
                        return;
                    }

                    if (request.Method == "GET" && request.Path == "/browser/next")
                    {
                        if (remoteIp != "127.0.0.1" && remoteIp != "::1")
                        {
                            WriteResponse(stream, 403, "Forbidden", "{\"ok\":false,\"error\":\"loopback_only\"}");
                            return;
                        }
                        long since = ParseSince(request.RawTarget);
                        long latestId;
                        Command command;
                        CommandQueue.GetNext(since, out latestId, out command);
                        if (since == -1) Log("browser page connected");
                        if (command != null) Log("browser fetched #" + command.Id + ": " + command.Action);
                        string commandJson = "null";
                        if (command != null)
                        {
                            commandJson = "{\"id\":" + command.Id
                                + ",\"action\":\"" + Escape(command.Action) + "\""
                                + ",\"query\":" + (command.Query == null ? "null" : "\"" + Escape(command.Query) + "\"")
                                + "}";
                        }
                        string json = "{\"ok\":true,\"latestId\":" + latestId + ",\"command\":" + commandJson + "}";
                        WriteCorsResponse(stream, 200, "OK", json);
                        return;
                    }

                    if (request.Method != "POST" || request.Path != "/command")
                    {
                        WriteResponse(stream, 404, "Not Found", "{\"ok\":false,\"error\":\"not_found\"}");
                        return;
                    }

                    string authError;
                    if (!VerifySignature(request.Headers, request.Body, out authError))
                    {
                        Log("auth rejected from " + remoteIp + ": " + authError);
                        WriteResponse(stream, 401, "Unauthorized", "{\"ok\":false,\"error\":\"" + authError + "\"}");
                        return;
                    }

                    string action;
                    string query;
                    string parseError;
                    if (!ParseCommand(request.Body, out action, out query, out parseError))
                    {
                        WriteResponse(stream, 400, "Bad Request", "{\"ok\":false,\"error\":\"" + parseError + "\"}");
                        return;
                    }

                    Log("command from " + remoteIp + ": " + action + (query != null ? " q=" + query : ""));
                    Command queued = CommandQueue.Add(action, query);
                    Log("queued #" + queued.Id + ": " + action);
                    WebSocketHub.Broadcast(queued);
                    WriteResponse(stream, 200, "OK", "{\"ok\":true,\"id\":" + queued.Id + "}");
                }
            }
            catch (Exception ex)
            {
                Log("handle error: " + ex.Message);
                try { client.Close(); } catch { }
            }
        }

        static bool IsAllowedIp(string ip)
        {
            if (_config.AllowedIps == null || _config.AllowedIps.Length == 0) return true;
            foreach (string allowed in _config.AllowedIps)
            {
                if (string.Equals(allowed, ip, StringComparison.Ordinal)) return true;
            }
            return false;
        }

        static bool VerifySignature(Dictionary<string, string> headers, string body, out string error)
        {
            error = null;
            string tsText, nonce, signature;
            if (!headers.TryGetValue("x-timestamp", out tsText) || !headers.TryGetValue("x-nonce", out nonce) || !headers.TryGetValue("x-signature", out signature))
            {
                error = "missing_auth_headers";
                return false;
            }
            long expires;
            long timestamp;
            if (!long.TryParse(tsText, out timestamp))
            {
                error = "bad_timestamp";
                return false;
            }
            long now = UnixNow();
            if (Math.Abs(now - timestamp) > 60)
            {
                error = "timestamp_out_of_range";
                return false;
            }
            if (string.IsNullOrEmpty(nonce) || nonce.Length < 8 || nonce.Length > 128)
            {
                error = "bad_nonce";
                return false;
            }
            string expected = Sign(_config.Secret, tsText, nonce, body);
            if (!FixedTimeEquals(expected, signature))
            {
                error = "bad_signature";
                return false;
            }
            lock (_nonceLock)
            {
                List<string> expired = new List<string>();
                foreach (KeyValuePair<string, long> pair in _nonces)
                {
                    if (pair.Value < now) expired.Add(pair.Key);
                }
                foreach (string key in expired) _nonces.Remove(key);
                if (_nonces.TryGetValue(nonce, out expires))
                {
                    error = "replayed_nonce";
                    return false;
                }
                _nonces[nonce] = now + 120;
            }
            return true;
        }

        static string Sign(string secret, string timestamp, string nonce, string body)
        {
            using (HMACSHA256 hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret)))
            {
                byte[] data = Encoding.UTF8.GetBytes(timestamp + "\n" + nonce + "\n" + body);
                return Hex(hmac.ComputeHash(data));
            }
        }

        static string Hex(byte[] data)
        {
            StringBuilder sb = new StringBuilder(data.Length * 2);
            foreach (byte b in data) sb.Append(b.ToString("x2"));
            return sb.ToString();
        }

        static bool FixedTimeEquals(string expected, string actual)
        {
            if (expected == null || actual == null || expected.Length != actual.Length) return false;
            int diff = 0;
            for (int i = 0; i < expected.Length; i++) diff |= expected[i] ^ actual[i];
            return diff == 0;
        }

        static long UnixNow()
        {
            return (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
        }

        static bool ParseCommand(string body, out string action, out string query, out string error)
        {
            action = null;
            query = null;
            error = null;
            try
            {
                Dictionary<string, object> dict = _json.Deserialize<Dictionary<string, object>>(body);
                if (dict == null) { error = "empty_body"; return false; }
                object actionValue;
                if (!dict.TryGetValue("action", out actionValue) || actionValue == null)
                {
                    error = "missing_action";
                    return false;
                }
                action = Convert.ToString(actionValue).Trim();
                if (action != "play" && action != "pause" && action != "resume" && action != "next" && action != "prev")
                {
                    error = "unknown_action";
                    return false;
                }
                object queryValue;
                if (dict.TryGetValue("query", out queryValue) && queryValue != null)
                {
                    query = Convert.ToString(queryValue).Trim();
                    if (query.Length > 100) query = query.Substring(0, 100);
                }
                if (action == "play" && string.IsNullOrEmpty(query))
                {
                    error = "missing_query";
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                error = "bad_json: " + ex.Message;
                return false;
            }
        }

        static string Escape(string text)
        {
            if (text == null) return "";
            return text.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", " ").Replace("\n", " ");
        }

        class RequestData
        {
            public string Method;
            public string Path;
            public string RawTarget;
            public Dictionary<string, string> Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public string Body = "";
        }

        static RequestData ReadRequest(NetworkStream stream)
        {
            MemoryStream ms = new MemoryStream();
            byte[] buffer = new byte[4096];
            int headerEnd = -1;
            while (headerEnd < 0 && ms.Length < 65536)
            {
                int read = stream.Read(buffer, 0, buffer.Length);
                if (read <= 0) break;
                ms.Write(buffer, 0, read);
                headerEnd = FindHeaderEnd(ms.GetBuffer(), (int)ms.Length);
            }
            if (headerEnd < 0) return null;
            byte[] raw = ms.ToArray();
            string headerText = Encoding.UTF8.GetString(raw, 0, headerEnd);
            string[] lines = headerText.Split(new string[] { "\r\n" }, StringSplitOptions.None);
            if (lines.Length == 0) return null;
            string[] first = lines[0].Split(' ');
            if (first.Length < 2) return null;
            RequestData request = new RequestData();
            request.Method = first[0].ToUpperInvariant();
            request.RawTarget = first[1];
            int queryIndex = first[1].IndexOf('?');
            request.Path = queryIndex >= 0 ? first[1].Substring(0, queryIndex) : first[1];
            for (int i = 1; i < lines.Length; i++)
            {
                int colon = lines[i].IndexOf(':');
                if (colon <= 0) continue;
                string name = lines[i].Substring(0, colon).Trim();
                string value = lines[i].Substring(colon + 1).Trim();
                request.Headers[name] = value;
            }

            int contentLength = 0;
            string lengthText;
            if (request.Headers.TryGetValue("content-length", out lengthText))
            {
                if (!int.TryParse(lengthText, out contentLength) || contentLength < 0)
                {
                    contentLength = 0;
                }
            }
            if (contentLength > 4096)
            {
                return null;
            }
            int bodyStart = headerEnd + 4;
            int already = raw.Length - bodyStart;
            if (already < 0) already = 0;
            byte[] bodyBytes = new byte[contentLength];
            int copied = Math.Min(already, contentLength);
            if (copied > 0) Array.Copy(raw, bodyStart, bodyBytes, 0, copied);
            int received = copied;
            while (received < contentLength)
            {
                int read = stream.Read(bodyBytes, received, contentLength - received);
                if (read <= 0) break;
                received += read;
            }
            request.Body = Encoding.UTF8.GetString(bodyBytes, 0, received);
            return request;
        }

        static int FindHeaderEnd(byte[] bytes, int length)
        {
            for (int i = 0; i <= length - 4; i++)
            {
                if (bytes[i] == 13 && bytes[i + 1] == 10 && bytes[i + 2] == 13 && bytes[i + 3] == 10) return i;
            }
            return -1;
        }

        static long ParseSince(string rawTarget)
        {
            try
            {
                int index = rawTarget.IndexOf("since=", StringComparison.OrdinalIgnoreCase);
                if (index < 0) return 0;
                string text = rawTarget.Substring(index + 6);
                int amp = text.IndexOf('&');
                if (amp >= 0) text = text.Substring(0, amp);
                long value;
                return long.TryParse(text, out value) ? value : 0;
            }
            catch
            {
                return 0;
            }
        }

        static void WriteCorsResponse(NetworkStream stream, int code, string reason, string json)
        {
            byte[] body = Encoding.UTF8.GetBytes(json ?? "");
            string header = "HTTP/1.1 " + code + " " + reason + "\r\n"
                + "Content-Type: application/json; charset=utf-8\r\n"
                + "Content-Length: " + body.Length + "\r\n"
                + "Access-Control-Allow-Origin: *\r\n"
                + "Access-Control-Allow-Methods: GET, OPTIONS\r\n"
                + "Access-Control-Allow-Headers: Content-Type\r\n"
                + "Access-Control-Allow-Private-Network: true\r\n"
                + "Cache-Control: no-store\r\n"
                + "Connection: close\r\n\r\n";
            byte[] headerBytes = Encoding.ASCII.GetBytes(header);
            stream.Write(headerBytes, 0, headerBytes.Length);
            if (body.Length > 0) stream.Write(body, 0, body.Length);
            stream.Flush();
        }

        static void WriteResponse(NetworkStream stream, int code, string reason, string json)
        {
            byte[] body = Encoding.UTF8.GetBytes(json);
            string header = "HTTP/1.1 " + code + " " + reason + "\r\n"
                + "Content-Type: application/json; charset=utf-8\r\n"
                + "Content-Length: " + body.Length + "\r\n"
                + "Connection: close\r\n\r\n";
            byte[] headerBytes = Encoding.ASCII.GetBytes(header);
            stream.Write(headerBytes, 0, headerBytes.Length);
            stream.Write(body, 0, body.Length);
            stream.Flush();
        }

        public static void Log(string message)
        {
            try
            {
                lock (_logLock)
                {
                    string dir = Path.GetDirectoryName(_config.LogFile);
                    if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                    File.AppendAllText(_config.LogFile, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + message + Environment.NewLine, Encoding.UTF8);
                }
            }
            catch { }
        }
    }

    static class FoliaCdp
    {
        static readonly JavaScriptSerializer _json = new JavaScriptSerializer();

        public static string Execute(Config config, string action, string query)
        {
            try
            {
                string expression = BuildExpression(action, query);
                string error = null;
                for (int attempt = 0; attempt < 6; attempt++)
                {
                    string wsUrl = FindOrLaunchTab(config);
                    if (wsUrl == null) return "folia_tab_not_found";
                    error = Evaluate(config, wsUrl, expression);
                    if (error == null) return null;
                    bool retryable = error == "bridge_not_ready"
                        || error.Contains("Execution context was destroyed")
                        || error == "cdp_closed";
                    if (!retryable) return error;
                    Thread.Sleep(1000);
                }
                return error;
            }
            catch (Exception ex)
            {
                return ex.Message;
            }
        }

        static string FindOrLaunchTab(Config config)
        {
            string ws = TryFindTab(config);
            if (ws != null) return ws;
            LaunchChrome(config);
            for (int i = 0; i < 60; i++)
            {
                Thread.Sleep(500);
                ws = TryFindTab(config);
                if (ws != null) return ws;
            }
            return null;
        }

        static string TryFindTab(Config config)
        {
            try
            {
                Uri folia = new Uri(config.FoliaUrl);
                string prefix = folia.Scheme + "://" + folia.Host;
                HttpWebRequest request = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:" + config.ChromeDebugPort + "/json/list");
                request.Timeout = 1200;
                request.ReadWriteTimeout = 1200;
                request.Proxy = null;
                using (WebResponse response = request.GetResponse())
                using (StreamReader reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
                {
                    string json = reader.ReadToEnd();
                    object[] targets = _json.DeserializeObject(json) as object[];
                    if (targets == null) return null;
                    foreach (object item in targets)
                    {
                        Dictionary<string, object> target = item as Dictionary<string, object>;
                        if (target == null) continue;
                        object typeValue, urlValue, wsValue;
                        if (!target.TryGetValue("type", out typeValue) || Convert.ToString(typeValue) != "page") continue;
                        if (!target.TryGetValue("url", out urlValue) || urlValue == null) continue;
                        if (!target.TryGetValue("webSocketDebuggerUrl", out wsValue) || wsValue == null) continue;
                        string url = Convert.ToString(urlValue);
                        if (url.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        {
                            return Convert.ToString(wsValue);
                        }
                    }
                }
            }
            catch
            {
                // Chrome debug port not open yet.
            }
            return null;
        }

        static void LaunchChrome(Config config)
        {
            string chromePath = config.ChromePath;
            if (string.IsNullOrEmpty(chromePath) || !File.Exists(chromePath))
            {
                string[] candidates = new string[]
                {
                    @"C:\Program Files\Google\Chrome\Application\chrome.exe",
                    @"C:\Program Files (x86)\Google\Chrome\Application\chrome.exe",
                    Path.Combine(Environment.GetEnvironmentVariable("LOCALAPPDATA") ?? "", @"Google\Chrome\Application\chrome.exe")
                };
                foreach (string candidate in candidates)
                {
                    if (File.Exists(candidate)) { chromePath = candidate; break; }
                }
            }
            if (string.IsNullOrEmpty(chromePath) || !File.Exists(chromePath))
            {
                throw new Exception("chrome.exe not found");
            }
            if (!Directory.Exists(config.ChromeProfileDir)) Directory.CreateDirectory(config.ChromeProfileDir);
            string args = "--remote-debugging-port=" + config.ChromeDebugPort
                + " --user-data-dir=" + config.ChromeProfileDir
                + " --no-first-run --no-default-browser-check"
                + " \"" + config.FoliaUrl + "\"";
            ProcessStartInfo info = new ProcessStartInfo();
            info.FileName = chromePath;
            info.Arguments = args;
            info.UseShellExecute = false;
            Process.Start(info);
            Program.Log("launched chrome for folia");
        }

        static string BuildExpression(string action, string query)
        {
            string method;
            string arg = "";
            if (action == "play")
            {
                method = "play";
                arg = _json.Serialize(query ?? "");
            }
            else
            {
                method = action;
            }
            return "(async function(){"
                + "var dl=Date.now()+15000;"
                + "while(!window.__foliaRemote && Date.now()<dl){await new Promise(function(r){setTimeout(r,250);});}"
                + "var api=window.__foliaRemote;"
                + "if(!api) return {ok:false,error:'bridge_not_ready'};"
                + "try{var ok=await api." + method + "(" + arg + ");return {ok:!!ok};}"
                + "catch(e){return {ok:false,error:String(e)};}"
                + "})()";
        }

        static string Evaluate(Config config, string wsUrl, string expression)
        {
            using (ClientWebSocket ws = new ClientWebSocket())
            {
                using (CancellationTokenSource connectCts = new CancellationTokenSource(5000))
                {
                    ws.ConnectAsync(new Uri(wsUrl), connectCts.Token).GetAwaiter().GetResult();
                }

                Dictionary<string, object> parameters = new Dictionary<string, object>();
                parameters["expression"] = expression;
                parameters["awaitPromise"] = true;
                parameters["returnByValue"] = true;
                Dictionary<string, object> payload = new Dictionary<string, object>();
                payload["id"] = 1;
                payload["method"] = "Runtime.evaluate";
                payload["params"] = parameters;
                string message = _json.Serialize(payload);
                byte[] sendBytes = Encoding.UTF8.GetBytes(message);
                using (CancellationTokenSource sendCts = new CancellationTokenSource(5000))
                {
                    ws.SendAsync(new ArraySegment<byte>(sendBytes), WebSocketMessageType.Text, true, sendCts.Token).GetAwaiter().GetResult();
                }

                byte[] receiveBuffer = new byte[8192];
                DateTime deadline = DateTime.UtcNow.AddSeconds(20);
                while (DateTime.UtcNow < deadline)
                {
                    MemoryStream ms = new MemoryStream();
                    bool endOfMessage = false;
                    while (!endOfMessage)
                    {
                        using (CancellationTokenSource receiveCts = new CancellationTokenSource(20000))
                        {
                            WebSocketReceiveResult result = ws.ReceiveAsync(new ArraySegment<byte>(receiveBuffer), receiveCts.Token).GetAwaiter().GetResult();
                            if (result.MessageType == WebSocketMessageType.Close) return "cdp_closed";
                            ms.Write(receiveBuffer, 0, result.Count);
                            endOfMessage = result.EndOfMessage;
                        }
                    }
                    string responseText = Encoding.UTF8.GetString(ms.ToArray());
                    Dictionary<string, object> response = _json.Deserialize<Dictionary<string, object>>(responseText);
                    if (response == null || !response.ContainsKey("id")) continue;

                    object errorObj;
                    if (response.TryGetValue("error", out errorObj) && errorObj != null)
                    {
                        return "cdp_error: " + _json.Serialize(errorObj);
                    }
                    Dictionary<string, object> resultObj = response["result"] as Dictionary<string, object>;
                    if (resultObj == null) return "cdp_empty_result";
                    object exceptionObj;
                    if (resultObj.TryGetValue("exceptionDetails", out exceptionObj) && exceptionObj != null)
                    {
                        return "javascript_exception";
                    }
                    Dictionary<string, object> remoteObj = resultObj["result"] as Dictionary<string, object>;
                    if (remoteObj == null) return "cdp_no_remote_result";
                    object valueObj;
                    if (!remoteObj.TryGetValue("value", out valueObj) || valueObj == null) return "cdp_no_value";
                    Dictionary<string, object> value = valueObj as Dictionary<string, object>;
                    if (value == null) return "cdp_bad_value";
                    object okObj;
                    bool ok = value.TryGetValue("ok", out okObj) && okObj is bool && (bool)okObj;
                    if (ok) return null;
                    object errObj;
                    if (value.TryGetValue("error", out errObj) && errObj != null) return Convert.ToString(errObj);
                    return "remote_returned_false";
                }
                return "cdp_timeout";
            }
        }
    }
}