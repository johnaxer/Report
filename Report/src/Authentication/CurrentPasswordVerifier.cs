using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Options;
using Report.Web.Options;

namespace Report.Web.Authentication;

public interface ICurrentPasswordVerifier
{
    Task<bool> VerifyAsync(string userId, string password, CancellationToken cancellationToken = default);
}

public sealed class Pop3CurrentPasswordVerifier(IOptionsMonitor<ReportOptions> options) : ICurrentPasswordVerifier
{
    public async Task<bool> VerifyAsync(string userId, string password, CancellationToken cancellationToken = default)
    {
        var settings = options.CurrentValue.Pop3;
        if (string.IsNullOrWhiteSpace(settings.Server) || string.IsNullOrEmpty(password)
            || userId.Any(c => c is '\r' or '\n') || password.Any(c => c is '\r' or '\n')
            || settings.CommunicationMode is not ("POP3S" or "STLS" or "None")) return false;
        using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        connectTimeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, settings.ConnectTimeoutSeconds)));
        using var client = new TcpClient();
        await client.ConnectAsync(settings.Server, settings.Port, connectTimeout.Token);
        using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        readTimeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, settings.ReadTimeoutSeconds)));
        Stream stream = client.GetStream();
        if (settings.CommunicationMode.Equals("POP3S", StringComparison.OrdinalIgnoreCase))
            stream = await TlsAsync(stream, settings.Server, readTimeout.Token);
        using var reader = new StreamReader(stream, Encoding.ASCII, false, leaveOpen: true);
        using var writer = new StreamWriter(stream, Encoding.ASCII, leaveOpen: true) { NewLine = "\r\n", AutoFlush = true };
        if (!IsOk(await ReadAsync(reader, readTimeout.Token))) return false;
        if (settings.CommunicationMode.Equals("STLS", StringComparison.OrdinalIgnoreCase))
        {
            await writer.WriteLineAsync("STLS".AsMemory(), readTimeout.Token);
            if (!IsOk(await ReadAsync(reader, readTimeout.Token))) return false;
            stream = await TlsAsync(stream, settings.Server, readTimeout.Token);
            reader.Dispose(); writer.Dispose();
            using var tlsReader = new StreamReader(stream, Encoding.ASCII, false, leaveOpen: true);
            using var tlsWriter = new StreamWriter(stream, Encoding.ASCII, leaveOpen: true) { NewLine = "\r\n", AutoFlush = true };
            return await CredentialsAsync(tlsReader, tlsWriter, userId, password, readTimeout.Token);
        }
        return await CredentialsAsync(reader, writer, userId, password, readTimeout.Token);
    }

    private static async Task<bool> CredentialsAsync(StreamReader reader, StreamWriter writer, string userId, string password, CancellationToken token)
    {
        await writer.WriteLineAsync($"USER {userId}".AsMemory(), token);
        if (!IsOk(await ReadAsync(reader, token))) return false;
        await writer.WriteLineAsync($"PASS {password}".AsMemory(), token);
        var ok = IsOk(await ReadAsync(reader, token));
        if (ok) { await writer.WriteLineAsync("QUIT".AsMemory(), token); await ReadAsync(reader, token); }
        return ok;
    }
    private static async Task<SslStream> TlsAsync(Stream stream, string host, CancellationToken token)
    { var ssl = new SslStream(stream, leaveInnerStreamOpen: false); await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = host }, token); return ssl; }
    private static async Task<string?> ReadAsync(StreamReader reader, CancellationToken token) => await reader.ReadLineAsync(token);
    private static bool IsOk(string? line) => line?.StartsWith("+OK", StringComparison.OrdinalIgnoreCase) == true;
}
