using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Options;
using VehicleImage.Api.Configuration;
using VehicleImage.Api.Exceptions;
using VehicleImage.Api.Services;

namespace VehicleImage.Api.Security;

public static class SsrfGuardHttpHandler
{
    public static SocketsHttpHandler Create(IServiceProvider services)
    {
        RetrievalOptions retrievalOptions = services
            .GetRequiredService<IOptions<RetrievalOptions>>()
            .Value;

        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.GZip |
                                    DecompressionMethods.Deflate |
                                    DecompressionMethods.Brotli,
            ConnectTimeout = TimeSpan.FromSeconds(retrievalOptions.ConnectTimeoutSeconds),
            PooledConnectionLifetime = TimeSpan.FromSeconds(retrievalOptions.PooledConnectionLifetimeSeconds),
            MaxResponseHeadersLength = 64,
            ConnectCallback = async (context, cancellationToken) =>
            {
                IPAddress[] addresses = await Dns.GetHostAddressesAsync(
                    context.DnsEndPoint.Host,
                    cancellationToken);

                IPAddress? safeIp = addresses.FirstOrDefault(
                    ip => !IngressSourceResolver.IsNonPublicIpAddress(ip));
                if (safeIp is null)
                {
                    throw ImageIngestionException.UnsafeDestination(
                        "Resolved destination IP address is loopback, private, or link-local and is not permitted.");
                }

                var socket = new Socket(
                    safeIp.AddressFamily,
                    SocketType.Stream,
                    ProtocolType.Tcp)
                {
                    NoDelay = true
                };

                try
                {
                    await socket.ConnectAsync(
                        new IPEndPoint(safeIp, context.DnsEndPoint.Port),
                        cancellationToken);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
        };
    }
}
