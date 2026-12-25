using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace PoroTool
{
    /// <summary>
    /// Connection to the local League client API (LCU). Keeps retrying in the
    /// background until the client is up, then exposes simple GET/POST helpers.
    /// A websocket to the client is used to detect when it closes, so the
    /// connection state stays accurate and reconnects happen automatically.
    /// </summary>
    class LeagueConnection
    {
        private readonly HttpClient http;
        private readonly HttpClient riotHttp;

        private readonly object connectLock = new object();
        private int retryLoopRunning;

        private ClientWebSocket socket;
        private string port;
        private string riotPort;

        public event Action OnConnected;
        public event Action OnDisconnected;

        /// <summary>Raised on the websocket thread when the gameflow phase changes
        /// (e.g. "ReadyCheck", "ChampSelect", "InProgress").</summary>
        public event Action<string> GameflowPhaseChanged;

        /// <summary>Raised on the websocket thread with the champ-select session
        /// each time it updates (used to time the last-second dodge).</summary>
        public event Action<JsonObject> ChampSelectSessionChanged;

        public bool IsConnected { get; private set; }

        /// <summary>True once the Riot Client chat port was found (needed for the reveal).</summary>
        public bool HasRiotClient => riotPort != null;

        /// <summary>
        /// The Riot Client API port/token from the last League command line.
        /// Unlike <see cref="HasRiotClient"/> these survive the League client
        /// closing - the Riot Client keeps running - so a restart-dodge can
        /// still ask it to start League again.
        /// </summary>
        public string LastRiotClientPort { get; private set; }
        public string LastRiotClientToken { get; private set; }

        static LeagueConnection()
        {
            // On .NET Framework ClientWebSocket has no per-socket certificate
            // callback, only the process-wide one. It accepts the League
            // client's self-signed certificate on the loopback address and
            // leaves every other host to normal validation.
            ServicePointManager.ServerCertificateValidationCallback = (sender, cert, chain, errors) =>
                errors == SslPolicyErrors.None
                || (sender is HttpWebRequest request && IsLoopback(request.RequestUri));
        }

        public LeagueConnection()
        {
            http = new HttpClient(NewLoopbackHandler());
            riotHttp = new HttpClient(NewLoopbackHandler());

            Task.Delay(2000).ContinueWith(_ => TryConnectOrRetry());
        }

        private static bool IsLoopback(Uri uri) => uri != null && uri.IsLoopback;

        /// <summary>
        /// Both local clients use a self-signed certificate. It is accepted only
        /// for requests to the loopback address; anything else is validated normally.
        /// </summary>
        private static HttpClientHandler NewLoopbackHandler()
        {
            return new HttpClientHandler
            {
                SslProtocols = SslProtocols.Tls12,
                ServerCertificateCustomValidationCallback = (msg, cert, chain, errors) =>
                    errors == SslPolicyErrors.None || IsLoopback(msg.RequestUri)
            };
        }

        private void TryConnectOrRetry()
        {
            // Exactly one retry loop at a time. Several used to pile up (every
            // failed websocket connect raised OnClose, which started another
            // loop), and two loops could connect twice and deliver every
            // event twice.
            if (Interlocked.CompareExchange(ref retryLoopRunning, 1, 0) != 0) return;

            Task.Run(async () =>
            {
                try
                {
                    while (!IsConnected)
                    {
                        TryConnect();
                        if (!IsConnected) await Task.Delay(2000);
                    }
                }
                finally
                {
                    Interlocked.Exchange(ref retryLoopRunning, 0);
                }

                // A disconnect right after connecting may have been ignored
                // while this loop was still marked as running.
                if (!IsConnected) TryConnectOrRetry();
            });
        }

        private void TryConnect()
        {
            ClientWebSocket candidate = null;
            try
            {
                lock (connectLock)
                {
                    if (IsConnected) return;

                    var credentials = LeagueUtils.FindClientCredentials();
                    if (credentials == null) return;
                    var (authToken, clientPort, riotToken, clientRiotPort) = credentials.Value;

                    var basicAuth = Convert.ToBase64String(Encoding.ASCII.GetBytes("riot:" + authToken));
                    http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", basicAuth);

                    // The Riot Client chat service lives on its own port with its own token.
                    if (riotToken.Length > 0 && clientRiotPort.Length > 0)
                    {
                        var riotAuth = Convert.ToBase64String(Encoding.ASCII.GetBytes("riot:" + riotToken));
                        riotHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", riotAuth);
                        riotPort = clientRiotPort;
                        LastRiotClientPort = clientRiotPort;
                        LastRiotClientToken = riotToken;
                    }

                    candidate = new ClientWebSocket();
                    candidate.Options.AddSubProtocol("wamp");
                    candidate.Options.SetRequestHeader("Authorization", "Basic " + basicAuth);
                    candidate.Options.KeepAliveInterval = TimeSpan.FromSeconds(30);

                    // This runs on the retry loop's pool thread, so blocking here
                    // can't deadlock. A client that is still starting up refuses
                    // the connection; that throws and counts as "not yet".
                    using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
                    {
                        candidate.ConnectAsync(new Uri("wss://127.0.0.1:" + clientPort + "/"), timeout.Token)
                                 .GetAwaiter().GetResult();

                        // Subscribe to the events we need (WAMP opcode 5 = SUBSCRIBE).
                        SendText(candidate, "[5,\"OnJsonApiEvent_lol-gameflow_v1_gameflow-phase\"]", timeout.Token);
                        SendText(candidate, "[5,\"OnJsonApiEvent_lol-champ-select_v1_session\"]", timeout.Token);
                    }

                    socket = candidate;
                    port = clientPort;
                    IsConnected = true;
                }

                var live = candidate;
                Task.Run(() => ReceiveLoopAsync(live));
                OnConnected?.Invoke();
            }
            catch
            {
                lock (connectLock)
                {
                    if (candidate != null && !ReferenceEquals(socket, candidate))
                    {
                        try { candidate.Dispose(); } catch { }
                    }
                    if (!ReferenceEquals(socket, candidate) || socket == null)
                    {
                        port = null;
                        riotPort = null;
                        IsConnected = false;
                    }
                }
            }
        }

        private static void SendText(ClientWebSocket ws, string text, CancellationToken token)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, token)
              .GetAwaiter().GetResult();
        }

        /// <summary>
        /// Reads frames until the client closes the socket (or the connection
        /// drops), then reports the disconnect.
        /// </summary>
        private async Task ReceiveLoopAsync(ClientWebSocket ws)
        {
            var buffer = new byte[16 * 1024];
            var message = new MemoryStream();
            try
            {
                while (ws.State == WebSocketState.Open)
                {
                    var result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close) break;

                    message.Write(buffer, 0, result.Count);
                    if (!result.EndOfMessage) continue;

                    if (result.MessageType == WebSocketMessageType.Text)
                        HandleMessage(Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length));
                    message.SetLength(0);
                }
            }
            catch
            {
                // A dropped connection ends up here; it is handled as a close.
            }
            finally
            {
                try { ws.Dispose(); } catch { }
                HandleDisconnect(ws);
            }
        }

        private void HandleDisconnect(ClientWebSocket closed)
        {
            lock (connectLock)
            {
                // Only the live socket counts; a socket that never finished
                // connecting (or was replaced) closing is not a disconnect.
                if (!ReferenceEquals(closed, socket)) return;

                port = null;
                riotPort = null;
                socket = null;
                IsConnected = false;
            }

            OnDisconnected?.Invoke();
            TryConnectOrRetry();
        }

        /// <summary>
        /// Handles WAMP event frames. Events arrive as [8, "topic", {data,eventType,uri}].
        /// </summary>
        private void HandleMessage(string text)
        {
            try
            {
                if (!(SimpleJson.DeserializeObject(text) is JsonArray frame) || frame.Count < 3) return;
                if (Convert.ToInt64(frame[0]) != 8) return;   // 8 = EVENT

                string topic = frame[1] as string;
                var payload = frame[2] as JsonObject;
                if (payload == null) return;
                payload.TryGetValue("data", out var data);

                if (topic == "OnJsonApiEvent_lol-gameflow_v1_gameflow-phase")
                    GameflowPhaseChanged?.Invoke(data as string);
                else if (topic == "OnJsonApiEvent_lol-champ-select_v1_session")
                    ChampSelectSessionChanged?.Invoke(data as JsonObject);
            }
            catch
            {
                // A malformed frame must never take down the socket.
            }
        }

        /// <summary>
        /// GET against the Riot Client API (chat/region), or null on 404 / when
        /// the Riot Client port was not found.
        /// </summary>
        public async Task<dynamic> GetRiotClient(string url)
        {
            if (!IsConnected || riotPort == null) return null;

            // ConfigureAwait(false): the download and the JSON parse run off
            // the UI thread; only the caller's own await comes back to it.
            var response = await riotHttp.GetAsync("https://127.0.0.1:" + riotPort + url).ConfigureAwait(false);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return null;

            return SimpleJson.DeserializeObject(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
        }

        /// <summary>
        /// GET request against the LCU. Returns the parsed JSON response
        /// (JsonObject/JsonArray), or null on a 404. Throws an
        /// OperationCanceledException when the token (or the 100 s limit) ends it.
        /// </summary>
        public async Task<dynamic> Get(string url, CancellationToken token = default)
        {
            if (!IsConnected) throw new InvalidOperationException("Not connected to the League client.");

            // ConfigureAwait(false): big responses (loot, inventories) are
            // parsed off the UI thread instead of freezing the window.
            var response = await http.GetAsync("https://127.0.0.1:" + port + url, token).ConfigureAwait(false);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return null;

            return SimpleJson.DeserializeObject(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
        }

        /// <summary>
        /// POST request against the LCU with a JSON body.
        /// </summary>
        public async Task Post(string url, string body)
        {
            await Request("POST", url, body).ConfigureAwait(false);
        }

        /// <summary>
        /// PUT request against the LCU with a JSON body.
        /// </summary>
        public Task<(int Status, string Content)> Put(string url, string body)
        {
            return Request("PUT", url, body);
        }

        /// <summary>
        /// Request against the LCU with any HTTP method and an optional JSON
        /// body. Returns the status code and the raw response content.
        /// </summary>
        public async Task<(int Status, string Content)> Request(string method, string url, string body, CancellationToken token = default)
        {
            if (!IsConnected) throw new InvalidOperationException("Not connected to the League client.");

            // net48 has no HttpMethod.Patch, so methods are built from strings.
            var request = new HttpRequestMessage(new HttpMethod(method), "https://127.0.0.1:" + port + url);
            if (!string.IsNullOrWhiteSpace(body))
                request.Content = new StringContent(body, Encoding.UTF8, "application/json");

            var response = await http.SendAsync(request, token).ConfigureAwait(false);
            return ((int)response.StatusCode, await response.Content.ReadAsStringAsync().ConfigureAwait(false));
        }
    }
}
