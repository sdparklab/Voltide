using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace Voltide.Core
{
    /// <summary>
    /// The generic external snapshot channel. It covers three jobs:
    ///
    ///   1. BuildJson   - build the one-shot JSON snapshot (--json).
    ///   2. StartServer - serve that snapshot over a named pipe so a consumer
    ///                    polling the tray answers in milliseconds instead of
    ///                    paying for a full device read.
    ///   3. TryQuery    - ask the running tray over the pipe (null when it is
    ///                    not running, so the caller falls back to a full read).
    ///
    /// The JSON shape is a fixed contract:
    ///   { "schemaVersion": 1,
    ///     "updatedAt": "2026-11-28T10:00:00Z",
    ///     "devices": [ { "id", "name", "model", "percent", "charging",
    ///                    "chargingKnown", "online", "stale", "sleeping",
    ///                    "transport", "detail", "error" } ] }
    /// percent stays null when a device is online but did not report a number,
    /// so a consumer never mistakes "unknown" for a stale percentage.
    /// See docs/snapshot-channel.md for the full contract.
    /// </summary>
    public static class SnapshotBridge
    {
        /// <summary>Version of the JSON document and of the pipe protocol.</summary>
        public const int SchemaVersion = 1;

        public const string PipeName = "Voltide.Snapshot.v1";

        // ------------------------------------------------------- JSON building

        public static string BuildJson(List<DeviceSnapshot> snaps, DateTime updatedAt)
        {
            StringBuilder sb = new StringBuilder(2048);
            sb.Append("{\"schemaVersion\":");
            sb.Append(SchemaVersion.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"updatedAt\":\"");
            sb.Append(updatedAt.ToUniversalTime().ToString(
                "yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
            sb.Append("\",\"devices\":[");

            // One row per id: a duplicated provider registration or two receivers
            // sharing a VID:PID would otherwise emit the same id twice, which
            // breaks consumers that associate devices by id.
            HashSet<string> seenIds = new HashSet<string>(StringComparer.Ordinal);
            bool first = true;
            for (int i = 0; i < snaps.Count; i++)
            {
                if (snaps[i] == null) continue;
                string id = DeviceId(snaps[i].Info, i);
                if (!seenIds.Add(id)) continue;
                if (!first) sb.Append(',');
                first = false;
                AppendDevice(sb, snaps[i], id);
            }

            sb.Append("]}");
            return sb.ToString();
        }

        private static void AppendDevice(StringBuilder sb, DeviceSnapshot s, string id)
        {
            DeviceInfo info = s.Info;
            DeviceReading r = s.Reading;

            sb.Append("{\"id\":");
            AppendString(sb, id);
            sb.Append(",\"name\":");
            AppendString(sb, info != null ? info.Name : null);
            sb.Append(",\"model\":");
            AppendString(sb, info != null ? info.Model : null);
            sb.Append(",\"percent\":");
            if (r != null && r.Percent.HasValue)
                sb.Append(r.Percent.Value.ToString(CultureInfo.InvariantCulture));
            else
                sb.Append("null");
            sb.Append(",\"charging\":");
            sb.Append(r != null && r.Charging ? "true" : "false");
            sb.Append(",\"chargingKnown\":");
            sb.Append(r != null && r.ChargingKnown ? "true" : "false");
            sb.Append(",\"online\":");
            sb.Append(r != null && r.Online ? "true" : "false");
            sb.Append(",\"stale\":");
            sb.Append(r != null && r.Stale ? "true" : "false");
            sb.Append(",\"sleeping\":");
            sb.Append(r != null && r.Sleeping ? "true" : "false");
            sb.Append(",\"transport\":");
            AppendString(sb, Transport(r != null ? r.Detail : null));
            sb.Append(",\"detail\":");
            AppendString(sb, r != null ? r.Detail : null);
            sb.Append(",\"error\":");
            AppendString(sb, r != null ? r.Error : null);
            sb.Append('}');
        }

        private static string DeviceId(DeviceInfo info, int index)
        {
            if (info != null && !string.IsNullOrEmpty(info.Id)) return info.Id;
            return "device-" + index.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>Detail reads like "2.4G" or "XInput 有线 · 充电中"; the segment
        /// before the separator is the transport label a consumer shows.</summary>
        private static string Transport(string detail)
        {
            if (string.IsNullOrEmpty(detail)) return null;
            int cut = detail.IndexOf('·');
            string head = cut >= 0 ? detail.Substring(0, cut) : detail;
            head = head.Trim();
            // A detail that starts with the cache label has no transport part:
            // the whole string is the stale marker, not a connection type.
            if (head.StartsWith("缓存", StringComparison.Ordinal)) return null;
            return head;
        }

        private static void AppendString(StringBuilder sb, string value)
        {
            if (value == null)
            {
                sb.Append("null");
                return;
            }

            sb.Append('"');
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        // Non-ASCII is escaped too: a consumer may decode stdout
                        // with the ANSI code page, which would turn Chinese
                        // device names into mojibake. ASCII-only output is
                        // identical under UTF-8 and GBK, and JSON.parse
                        // restores the original text.
                        if (c < 0x20 || c > 0x7e)
                            sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        else
                            sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
        }

        // --------------------------------------------------------- named pipe

        /// <summary>
        /// Serves "GET" requests with whatever snapshotJson returns. Runs on a
        /// background thread for the life of the process; a client that
        /// disconnects mid-write just restarts the listener.
        /// </summary>
        public static void StartServer(Func<string> snapshotJson)
        {
            if (snapshotJson == null) return;
            Thread worker = new Thread(delegate() { Serve(snapshotJson); });
            worker.IsBackground = true;
            worker.Name = "Voltide snapshot pipe";
            worker.Start();
        }

        // A client must send its request shortly after connecting; without this
        // a single idle connection would wedge the one-thread server forever.
        private const int ServerRequestTimeoutMs = 1000;
        // Hard cap on the reply: a stuck or hostile server must not be able to
        // make the client allocate without limit.
        private const int MaxSnapshotBytes = 256 * 1024;

        private static void Serve(Func<string> snapshotJson)
        {
            while (true)
            {
                try
                {
                    using (NamedPipeServerStream server = new NamedPipeServerStream(
                        PipeName, PipeDirection.InOut, 1,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous,
                        0, 0, CreatePipeSecurity()))
                    {
                        server.WaitForConnection();

                        string request = ReadRequest(server, ServerRequestTimeoutMs);
                        if (request != null && request.Trim() == "GET")
                        {
                            byte[] payload = new UTF8Encoding(false).GetBytes(snapshotJson());
                            server.Write(payload, 0, payload.Length);
                            server.Flush();
                        }
                    }
                }
                catch (Exception)
                {
                    // A client that disconnects mid-write is normal; back off a
                    // little so a stuck pipe cannot spin the CPU.
                    Thread.Sleep(500);
                }
            }
        }

        /// <summary>Reads the request line with a deadline, or null on timeout.</summary>
        private static string ReadRequest(Stream stream, int timeoutMs)
        {
            byte[] buffer = new byte[64];
            int total = 0;
            int deadline = Environment.TickCount + timeoutMs;
            while (total < buffer.Length)
            {
                int left = deadline - Environment.TickCount;
                if (left <= 0) return null;
                IAsyncResult ar = stream.BeginRead(buffer, total, buffer.Length - total, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(left))
                {
                    // A pending read would make Dispose block until the client
                    // closes; cancel it so the listener restarts promptly.
                    CancelPendingIo(stream);
                    return null;
                }
                int read = stream.EndRead(ar);
                if (read <= 0) break;
                total += read;
                for (int i = 0; i < total; i++)
                {
                    if (buffer[i] == (byte)'\n')
                        return Encoding.UTF8.GetString(buffer, 0, i);
                }
            }
            return total > 0 ? Encoding.UTF8.GetString(buffer, 0, total) : null;
        }

        /// <summary>
        /// An explicit ACL is required: the default pipe descriptor would let
        /// any local process write to this pipe and pose as the tray's answer,
        /// and no caller can tighten it after the fact. Only the current user,
        /// SYSTEM and Administrators may read or write.
        /// </summary>
        private static PipeSecurity CreatePipeSecurity()
        {
            PipeSecurity security = new PipeSecurity();

            using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
            {
                if (identity.User != null)
                {
                    security.AddAccessRule(new PipeAccessRule(
                        identity.User, PipeAccessRights.ReadWrite, AccessControlType.Allow));
                }
            }

            security.AddAccessRule(new PipeAccessRule(
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                PipeAccessRights.ReadWrite, AccessControlType.Allow));
            security.AddAccessRule(new PipeAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                PipeAccessRights.ReadWrite, AccessControlType.Allow));

            return security;
        }

        /// <summary>
        /// Returns the tray's snapshot, or null when the tray is not running or
        /// does not answer within the timeout. The timeout covers connecting and
        /// reading the whole reply, and the reply is capped in size.
        /// </summary>
        public static string TryQuery(int timeoutMs)
        {
            int deadline = Environment.TickCount + timeoutMs;
            NamedPipeClientStream client = null;
            try
            {
                client = new NamedPipeClientStream(
                    ".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);

                int left = deadline - Environment.TickCount;
                if (left <= 0) return null;
                client.Connect(left);

                // The pipe name lives in the global namespace, so another
                // local account can register the same name before the tray
                // does. Only trust a server run by this user.
                if (!IsServerCurrentUser(client)) return null;

                byte[] request = new UTF8Encoding(false).GetBytes("GET\n");
                left = deadline - Environment.TickCount;
                if (left <= 0) return null;
                IAsyncResult write = client.BeginWrite(request, 0, request.Length, null, null);
                if (!write.AsyncWaitHandle.WaitOne(left))
                {
                    CancelPendingIo(client);
                    return null;
                }
                client.EndWrite(write);

                return ReadReply(client, deadline);
            }
            catch (Exception)
            {
                return null;
            }
            finally
            {
                if (client != null)
                {
                    // Disposing with a read still pending can block until the
                    // server closes the pipe, which would spend the caller's
                    // whole timeout twice. Let a pool thread pay that cost.
                    NamedPipeClientStream closing = client;
                    ThreadPool.QueueUserWorkItem(delegate
                    {
                        try { closing.Dispose(); }
                        catch (Exception) { }
                    });
                }
            }
        }

        private static string ReadReply(Stream stream, int deadline)
        {
            byte[] buffer = new byte[8192];
            MemoryStream data = new MemoryStream();
            while (data.Length < MaxSnapshotBytes)
            {
                int left = deadline - Environment.TickCount;
                if (left <= 0) return null;
                int take = (int)Math.Min(buffer.Length, MaxSnapshotBytes - data.Length);
                IAsyncResult ar = stream.BeginRead(buffer, 0, take, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(left))
                {
                    CancelPendingIo(stream);
                    return null;
                }
                int read = stream.EndRead(ar);
                if (read <= 0) break;
                data.Write(buffer, 0, read);
            }
            return Encoding.UTF8.GetString(data.ToArray());
        }

        /// <summary>
        /// True when the pipe server process runs as the current user. Rejects
        /// the same-name pipe another local account could have created first.
        /// </summary>
        private static bool IsServerCurrentUser(NamedPipeClientStream client)
        {
            IntPtr process = IntPtr.Zero;
            IntPtr token = IntPtr.Zero;
            try
            {
                int pid;
                if (!GetNamedPipeServerProcessId(client.SafePipeHandle, out pid)) return false;

                process = OpenProcess(ProcessQueryLimitedInformation, false, pid);
                if (process == IntPtr.Zero) return false;
                if (!OpenProcessToken(process, TokenQuery, out token)) return false;

                int needed;
                GetTokenInformation(token, TokenUser, IntPtr.Zero, 0, out needed);
                if (needed <= 0) return false;

                IntPtr buffer = Marshal.AllocHGlobal(needed);
                try
                {
                    if (!GetTokenInformation(token, TokenUser, buffer, needed, out needed)) return false;
                    IntPtr sid = Marshal.ReadIntPtr(buffer); // TOKEN_USER.User.Sid
                    if (sid == IntPtr.Zero) return false;

                    using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
                    {
                        if (identity.User == null) return false;
                        return identity.User.Equals(new SecurityIdentifier(sid));
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
            catch (Exception)
            {
                return false;
            }
            finally
            {
                if (token != IntPtr.Zero) CloseHandle(token);
                if (process != IntPtr.Zero) CloseHandle(process);
            }
        }

        private const int ProcessQueryLimitedInformation = 0x1000;
        private const int TokenQuery = 0x0008;
        private const int TokenUser = 1;

        /// <summary>
        /// Aborts an in-flight overlapped operation. Without this, disposing a
        /// pipe with a pending read can wait for the peer to close, turning a
        /// timeout into an indefinite block.
        /// </summary>
        private static void CancelPendingIo(Stream stream)
        {
            PipeStream pipe = stream as PipeStream;
            if (pipe == null) return;
            try
            {
                CancelIoEx(pipe.SafePipeHandle, IntPtr.Zero);
            }
            catch (Exception)
            {
            }
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CancelIoEx(SafePipeHandle file, IntPtr overlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetNamedPipeServerProcessId(
            SafePipeHandle pipe, out int serverProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(int access, bool inheritHandle, int processId);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(
            IntPtr processHandle, int desiredAccess, out IntPtr tokenHandle);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool GetTokenInformation(
            IntPtr tokenHandle, int informationClass, IntPtr information,
            int informationLength, out int returnLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);

        /// <summary>
        /// True when the reply is a complete snapshot document: syntactically
        /// valid JSON (balanced brackets, terminated strings and escapes), a
        /// top-level object whose devices value is an array, and a numeric
        /// schemaVersion equal to <see cref="SchemaVersion"/>. Used by --query
        /// so a truncated or foreign reply falls back to a full read instead of
        /// being written to stdout verbatim.
        /// </summary>
        public static bool IsValidSnapshot(string json)
        {
            if (string.IsNullOrEmpty(json)) return false;
            SnapshotJsonCursor cursor = new SnapshotJsonCursor(json);
            cursor.SkipWhitespace();
            int schemaVersion;
            if (!cursor.TryReadSnapshotObject(out schemaVersion)) return false;
            cursor.SkipWhitespace();
            return cursor.AtEnd && schemaVersion == SchemaVersion;
        }

        /// <summary>
        /// Minimal validating JSON cursor for the snapshot reply. It exists so
        /// IsValidSnapshot can prove the whole document is well formed without
        /// pulling in a JSON library; it only understands the subset a snapshot
        /// uses and rejects everything else.
        /// </summary>
        private sealed class SnapshotJsonCursor
        {
            // A snapshot nests three levels deep. A hostile reply must not be
            // able to drive the recursive descent into a stack overflow.
            private const int MaxDepth = 64;

            private readonly string _text;
            private int _index;
            private int _depth;

            public SnapshotJsonCursor(string text)
            {
                _text = text;
                _index = 0;
            }

            public bool AtEnd { get { return _index >= _text.Length; } }

            private char Current { get { return _text[_index]; } }

            public void SkipWhitespace()
            {
                while (_index < _text.Length)
                {
                    char c = _text[_index];
                    if (c != ' ' && c != '\t' && c != '\r' && c != '\n') return;
                    _index++;
                }
            }

            /// <summary>
            /// Parses the top-level object and reports its schemaVersion. The
            /// devices property must be an array; other properties are parsed
            /// and discarded so unknown additions stay forward compatible.
            /// </summary>
            public bool TryReadSnapshotObject(out int schemaVersion)
            {
                schemaVersion = 0;
                if (!TryConsume('{')) return false;
                if (!EnterContainer()) return false;
                try
                {
                    bool hasSchemaVersion = false;
                    bool hasDevices = false;

                    SkipWhitespace();
                    if (TryConsume('}')) return false;

                    while (true)
                    {
                        SkipWhitespace();
                        string name;
                        if (!TryReadString(out name)) return false;
                        SkipWhitespace();
                        if (!TryConsume(':')) return false;
                        SkipWhitespace();

                        if (name == "schemaVersion")
                        {
                            double value;
                            if (!TryReadNumber(out value)) return false;
                            if (value != (double)SchemaVersion) return false;
                            schemaVersion = SchemaVersion;
                            hasSchemaVersion = true;
                        }
                        else if (name == "devices")
                        {
                            if (AtEnd || Current != '[') return false;
                            if (!TryReadValue()) return false;
                            hasDevices = true;
                        }
                        else
                        {
                            if (!TryReadValue()) return false;
                        }

                        SkipWhitespace();
                        if (TryConsume(',')) continue;
                        if (TryConsume('}')) return hasSchemaVersion && hasDevices;
                        return false;
                    }
                }
                finally
                {
                    _depth--;
                }
            }

            public bool TryReadValue()
            {
                SkipWhitespace();
                if (AtEnd) return false;

                char c = Current;
                if (c == '{') return TryReadObject();
                if (c == '[') return TryReadArray();
                if (c == '"')
                {
                    string ignored;
                    return TryReadString(out ignored);
                }
                if (c == 't') return TryConsumeLiteral("true");
                if (c == 'f') return TryConsumeLiteral("false");
                if (c == 'n') return TryConsumeLiteral("null");

                double number;
                return TryReadNumber(out number);
            }

            private bool TryReadObject()
            {
                if (!TryConsume('{')) return false;
                if (!EnterContainer()) return false;
                try
                {
                    SkipWhitespace();
                    if (TryConsume('}')) return true;

                    while (true)
                    {
                        SkipWhitespace();
                        string name;
                        if (!TryReadString(out name)) return false;
                        SkipWhitespace();
                        if (!TryConsume(':')) return false;
                        if (!TryReadValue()) return false;
                        SkipWhitespace();
                        if (TryConsume(',')) continue;
                        return TryConsume('}');
                    }
                }
                finally
                {
                    _depth--;
                }
            }

            private bool TryReadArray()
            {
                if (!TryConsume('[')) return false;
                if (!EnterContainer()) return false;
                try
                {
                    SkipWhitespace();
                    if (TryConsume(']')) return true;

                    while (true)
                    {
                        if (!TryReadValue()) return false;
                        SkipWhitespace();
                        if (TryConsume(',')) continue;
                        return TryConsume(']');
                    }
                }
                finally
                {
                    _depth--;
                }
            }

            private bool TryReadString(out string value)
            {
                value = null;
                if (!TryConsume('"')) return false;

                StringBuilder sb = new StringBuilder();
                while (!AtEnd)
                {
                    char c = Current;
                    if (c == '"')
                    {
                        _index++;
                        value = sb.ToString();
                        return true;
                    }

                    if (c == '\\')
                    {
                        _index++;
                        if (AtEnd) return false;
                        char escape = Current;
                        switch (escape)
                        {
                            case '"':
                            case '\\':
                            case '/':
                            case 'b':
                            case 'f':
                            case 'n':
                            case 'r':
                            case 't':
                                sb.Append(escape);
                                _index++;
                                break;
                            case 'u':
                                _index++;
                                if (_index + 4 > _text.Length) return false;
                                int code = 0;
                                for (int k = 0; k < 4; k++)
                                {
                                    int hex = HexValue(_text[_index + k]);
                                    if (hex < 0) return false;
                                    code = code * 16 + hex;
                                }
                                _index += 4;
                                sb.Append((char)code);
                                break;
                            default:
                                return false;
                        }
                        continue;
                    }

                    // Unescaped control characters are not legal JSON.
                    if (c < 0x20) return false;
                    sb.Append(c);
                    _index++;
                }
                return false;
            }

            private bool TryReadNumber(out double value)
            {
                value = 0;
                int start = _index;

                if (!AtEnd && Current == '-') _index++;
                if (AtEnd) return FailNumber(start);

                if (Current == '0')
                {
                    _index++;
                }
                else if (Current >= '1' && Current <= '9')
                {
                    _index++;
                    while (!AtEnd && IsDigit(Current)) _index++;
                }
                else
                {
                    return FailNumber(start);
                }

                if (!AtEnd && Current == '.')
                {
                    _index++;
                    if (AtEnd || !IsDigit(Current)) return FailNumber(start);
                    while (!AtEnd && IsDigit(Current)) _index++;
                }

                if (!AtEnd && (Current == 'e' || Current == 'E'))
                {
                    _index++;
                    if (!AtEnd && (Current == '+' || Current == '-')) _index++;
                    if (AtEnd || !IsDigit(Current)) return FailNumber(start);
                    while (!AtEnd && IsDigit(Current)) _index++;
                }

                string token = _text.Substring(start, _index - start);
                return double.TryParse(token, NumberStyles.Float,
                    CultureInfo.InvariantCulture, out value);
            }

            private bool FailNumber(int start)
            {
                _index = start;
                return false;
            }

            private bool TryConsumeLiteral(string literal)
            {
                if (_index + literal.Length > _text.Length) return false;
                if (string.CompareOrdinal(_text, _index, literal, 0, literal.Length) != 0)
                    return false;
                _index += literal.Length;
                return true;
            }

            private bool TryConsume(char c)
            {
                if (AtEnd || Current != c) return false;
                _index++;
                return true;
            }

            private bool EnterContainer()
            {
                _depth++;
                if (_depth <= MaxDepth) return true;
                _depth--;
                return false;
            }

            private static bool IsDigit(char c)
            {
                return c >= '0' && c <= '9';
            }

            private static int HexValue(char c)
            {
                if (c >= '0' && c <= '9') return c - '0';
                if (c >= 'a' && c <= 'f') return c - 'a' + 10;
                if (c >= 'A' && c <= 'F') return c - 'A' + 10;
                return -1;
            }
        }

        /// <summary>
        /// True when the reply carries no devices (a tray that just started) or
        /// is null/empty/whitespace. --query treats this as "ask for a full read
        /// instead".
        /// </summary>
        public static bool IsEmptySnapshot(string json)
        {
            if (string.IsNullOrEmpty(json)) return true;
            if (json.Trim().Length == 0) return true;
            return json.IndexOf("\"devices\":[]", StringComparison.Ordinal) >= 0;
        }
    }
}
