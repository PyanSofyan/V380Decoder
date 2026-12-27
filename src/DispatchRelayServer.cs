using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace V380Decoder.src
{
    public class DispatchRelayServer
    {
        private const string dispatchUrl = "http://dispa1.av380.net:8001/api/v1/get_stream_server";
        private static readonly JsonSerializerOptions _jsonOptions = new()
        {
            TypeInfoResolver = AppJsonSerializerContext.Default,
            PropertyNameCaseInsensitive = true
        };

        // Preserve the existing public entry point and default port.
        public static Task<string> GetServerIPAsync(int deviceId) =>
            GetServerIPAsync(deviceId, 8800, null, CancellationToken.None);

        public static async Task<string> GetServerIPAsync(int deviceId, int port, string currentRelay,
            CancellationToken cancellationToken)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                long timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                int platform = 10001; // 20001 pano device
                string baseString = $"dev_id={deviceId}&platform={platform}&timestamp={timestamp}hsdata2022";
                DispatchRequest request = new()
                {
                    dev_id = deviceId,
                    platform = platform,
                    timestamp = timestamp,
                    sign = ComputeSha1Hash(baseString)
                };

                using var content = new StringContent(JsonSerializer.Serialize(request, _jsonOptions), Encoding.UTF8, "application/json");
                using var client = new HttpClient();
                using var response = await client.PostAsync(dispatchUrl, content, deadline.Token);
                if (!response.IsSuccessStatusCode) return string.Empty;
                string responseBody = await response.Content.ReadAsStringAsync(deadline.Token);
                var result = JsonSerializer.Deserialize<DispatchResult>(responseBody, _jsonOptions);
                return await SelectReachableRelayAsync(result, port, currentRelay, IsServerReachableAsync, deadline.Token);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested &&
                ex is HttpRequestException or JsonException or IOException or OperationCanceledException)
            {
                // A failed dispatcher request must not leak its response or stop a running decoder.
                return string.Empty;
            }
        }

        internal static async Task<string> SelectReachableRelayAsync(DispatchResult result, int port,
            string currentRelay, Func<string, int, CancellationToken, Task<bool>> probe, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (result?.code != 2000 || result.data == null) return string.Empty;
            IPAddress.TryParse(currentRelay, out var current);
            var seen = new HashSet<IPAddress>();
            foreach (var item in result.data)
            {
                ct.ThrowIfCancellationRequested();
                if (!IPAddress.TryParse(item?.ip, out var address) ||
                    address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) ||
                    address.Equals(current) || !seen.Add(address)) continue;
                string candidate = address.ToString();
                bool reachable = await probe(candidate, port, ct);
                ct.ThrowIfCancellationRequested();
                if (reachable) return candidate;
            }
            return string.Empty; // retain current relay if no reachable alternative
        }

        private static string ComputeSha1Hash(string input)
        {
            using SHA1 sha1 = SHA1.Create();
            byte[] hashBytes = sha1.ComputeHash(Encoding.UTF8.GetBytes(input));
            return BitConverter.ToString(hashBytes).Replace("-", "").ToLower();
        }

        private static async Task<bool> IsServerReachableAsync(string ip, int port, CancellationToken cancellationToken)
        {
            using var client = new TcpClient();
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(3));
                await client.ConnectAsync(ip, port, timeout.Token);
                return client.Connected;
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                return false;
            }
        }
    }
}
