using System.Net;
using System.Net.Sockets;
using System.Text;

namespace DicomArchive.Server.Services.Hl7;

/// <summary>
/// MLLP (Minimal Lower Layer Protocol) listener for HL7 v2 from the RIS / interface engine.
/// Frame: &lt;VT 0x0B&gt; message &lt;FS 0x1C&gt;&lt;CR 0x0D&gt;; every message is answered with an ACK in
/// the same framing. Messages on one connection are processed strictly in order (HL7
/// senders wait for each ACK); separate connections run in parallel.
/// Enabled with HL7_ENABLED=true; HL7_ALLOWED_IPS restricts which hosts may connect.
/// </summary>
public sealed class MllpListenerService(
    IServiceScopeFactory scopes,
    Hl7Options options,
    ILogger<MllpListenerService> logger) : BackgroundService
{
    private const byte StartBlock = 0x0B, EndBlock = 0x1C, CarriageReturn = 0x0D;
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(10);
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, throwOnInvalidBytes: true);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Enabled)
        {
            logger.LogInformation("HL7 listener disabled (set HL7_ENABLED=true to accept orders)");
            return;
        }

        // A failure here (port in use, no IPv6, …) must never stop the archive: image
        // ingest matters more than the order interface. Log loudly and retry the bind.
        while (!stoppingToken.IsCancellationRequested)
        {
            TcpListener? listener = null;
            try
            {
                listener = CreateListener();
                logger.LogInformation("HL7 MLLP listener on port {Port}{Allow}", options.Port,
                    options.AllowedIps.Count > 0 ? $" (allowed: {string.Join(", ", options.AllowedIps)})" : "");
                while (!stoppingToken.IsCancellationRequested)
                {
                    var client = await listener.AcceptTcpClientAsync(stoppingToken);
                    _ = Task.Run(() => HandleConnectionAsync(client, stoppingToken), stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogCritical(ex, "HL7 MLLP listener on port {Port} failed — retrying in 30 s (orders are not being received)",
                    options.Port);
                try { await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken); }
                catch (OperationCanceledException) { break; }
            }
            finally
            {
                listener?.Stop();
            }
        }
    }

    /// <summary>Dual-stack where the host supports IPv6, otherwise IPv4 only.</summary>
    private TcpListener CreateListener()
    {
        if (Socket.OSSupportsIPv6)
        {
            try
            {
                var dual = new TcpListener(IPAddress.IPv6Any, options.Port);
                dual.Server.DualMode = true;
                dual.Start();
                return dual;
            }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.AddressFamilyNotSupported
                                                                or SocketError.ProtocolNotSupported)
            {
                // IPv6 compiled in but unavailable (common in containers): fall back below.
            }
        }
        var v4 = new TcpListener(IPAddress.Any, options.Port);
        v4.Start();
        return v4;
    }

    private async Task HandleConnectionAsync(TcpClient client, CancellationToken stoppingToken)
    {
        var endpoint = client.Client.RemoteEndPoint as IPEndPoint;
        var remote = endpoint?.ToString() ?? "unknown";
        using (client)
        {
            if (!options.IsAllowed(endpoint?.Address))
            {
                logger.LogWarning("HL7 connection from {Remote} refused (not in HL7_ALLOWED_IPS)", remote);
                return;
            }
            logger.LogInformation("HL7 connection from {Remote}", remote);

            var stream = client.GetStream();
            var buffer = new byte[64 * 1024];
            var message = new MemoryStream();
            var inFrame = false;
            try
            {
                while (!stoppingToken.IsCancellationRequested)
                {
                    using var idle = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    idle.CancelAfter(IdleTimeout);
                    var n = await stream.ReadAsync(buffer, idle.Token);
                    if (n == 0) break; // peer closed

                    for (int i = 0; i < n; i++)
                    {
                        var b = buffer[i];
                        if (!inFrame)
                        {
                            if (b == StartBlock) { inFrame = true; message.SetLength(0); }
                            continue; // bytes outside a frame are ignored
                        }
                        if (b == EndBlock && (i + 1 >= n || buffer[i + 1] == CarriageReturn))
                        {
                            if (i + 1 < n) i++; // consume CR (a CR split into the next read is skipped as out-of-frame)
                            inFrame = false;
                            var ack = await ProcessAsync(message.ToArray(), remote, stoppingToken);
                            await WriteFrameAsync(stream, ack, stoppingToken);
                            continue;
                        }
                        message.WriteByte(b);
                        if (message.Length > options.MaxMessageBytes)
                        {
                            logger.LogWarning("HL7 message from {Remote} exceeds {Max} bytes — rejected", remote, options.MaxMessageBytes);
                            await WriteFrameAsync(stream, Hl7Ack.Build(null, "AE", "Message too large"), stoppingToken);
                            inFrame = false;
                            message.SetLength(0);
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogInformation("HL7 connection from {Remote} idle — closed", remote);
            }
            catch (Exception ex) when (ex is IOException or SocketException)
            {
                logger.LogInformation("HL7 connection from {Remote} closed: {Error}", remote, ex.Message);
            }
        }
    }

    private async Task<string> ProcessAsync(byte[] bytes, string remote, CancellationToken ct)
    {
        string text;
        try { text = StrictUtf8.GetString(bytes); }
        catch (DecoderFallbackException) { text = Encoding.Latin1.GetString(bytes); } // common for older RIS

        await using var scope = scopes.CreateAsyncScope();
        var handler = scope.ServiceProvider.GetRequiredService<Hl7OrderService>();
        return await handler.HandleAsync(text, "mllp", remote, ct);
    }

    private static async Task WriteFrameAsync(NetworkStream stream, string ack, CancellationToken ct)
    {
        var payload = Encoding.UTF8.GetBytes(ack);
        var frame = new byte[payload.Length + 3];
        frame[0] = StartBlock;
        payload.CopyTo(frame, 1);
        frame[^2] = EndBlock;
        frame[^1] = CarriageReturn;
        await stream.WriteAsync(frame, ct);
    }
}
