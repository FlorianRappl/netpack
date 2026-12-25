namespace NetPack.Server;

using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;

/// <summary>
/// Where a server can be reached. It uses HTTPS as soon as there is a certificate, which is
/// a file in the PEM format like the ones created by <c>mkcert</c>.
/// </summary>
sealed class ServerAddress
{
    private readonly X509Certificate2? _certificate;
    private readonly X509Certificate2Collection _chain = [];
    private readonly string _host;
    private readonly int _port;

    public ServerAddress(string host, int port, string? certFile = null, string? keyFile = null)
    {
        _host = IPAddress.TryParse(host, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{ip}]" : host;
        _port = port;

        if (!string.IsNullOrEmpty(certFile))
        {
            _certificate = Load(certFile, string.IsNullOrEmpty(keyFile) ? null : keyFile);
            _chain.ImportFromPemFile(GetFile(certFile));
        }
        else if (!string.IsNullOrEmpty(keyFile))
        {
            throw new InvalidOperationException("There is a --keyfile, but no --certfile.");
        }
    }

    public string Url => $"{(_certificate is null ? "http" : "https")}://{_host}:{_port}";

    public void Apply(IWebHostBuilder builder)
    {
        builder.UseUrls(Url);

        if (_certificate is not null)
        {
            // Not part of the slim builder.
            builder.UseKestrelHttpsConfiguration();
            builder.ConfigureKestrel(options => options.ConfigureHttpsDefaults(https =>
            {
                https.ServerCertificate = _certificate;
                https.ServerCertificateChain = _chain;
            }));
        }
    }

    /// <summary>Prints what to enter in a browser. This is only known once the server is
    /// running, as it might have selected the port.</summary>
    public static void Print(WebApplication app)
    {
        foreach (var url in app.Urls)
        {
            foreach (var (label, link) in GetLinks(url, GetNetworkAddresses()))
            {
                Console.WriteLine("            {0,-8} {1}/", label + ":", link);
            }
        }
    }

    /// <summary>
    /// Turns the address a server listens on into those that lead to it. One for all network
    /// interfaces is none that could be opened, neither here nor by other devices.
    /// </summary>
    internal static IEnumerable<(string Label, string Link)> GetLinks(string url, IEnumerable<string> networkAddresses)
    {
        var scheme = url[..url.IndexOf(':')];
        var port = url[(url.LastIndexOf(':') + 1)..].TrimEnd('/');
        var host = url[(scheme.Length + 3)..url.LastIndexOf(':')];

        if (host is not ("0.0.0.0" or "[::]" or "*" or "+"))
        {
            return [(host is "localhost" or "[::1]" || host.StartsWith("127.", StringComparison.Ordinal) ? "Local" : "Network", $"{scheme}://{host}:{port}")];
        }

        return [("Local", $"{scheme}://localhost:{port}"), .. networkAddresses.Select(m => ("Network", $"{scheme}://{m}:{port}"))];
    }

    private static IEnumerable<string> GetNetworkAddresses()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(m => m.OperationalStatus == OperationalStatus.Up && m.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .SelectMany(m => m.GetIPProperties().UnicastAddresses)
                .Select(m => m.Address)
                .Where(m => m.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(m))
                .Select(m => m.ToString())
                .Distinct()
                .ToList();
        }
        catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException)
        {
            // Not worth it to fail for.
            return [];
        }
    }

    private static string GetFile(string name)
    {
        var path = Path.Combine(Environment.CurrentDirectory, name);
        return File.Exists(path) ? path : throw new InvalidOperationException($"The file '{name}' does not exist.");
    }

    private static X509Certificate2 Load(string certFile, string? keyFile)
    {
        var certPath = GetFile(certFile);
        var keyPath = keyFile is null ? null : GetFile(keyFile);

        try
        {
            // Without a file of its own the key is expected next to the certificate.
            var certificate = X509Certificate2.CreateFromPemFile(certPath, keyPath);

            if (!OperatingSystem.IsWindows())
            {
                return certificate;
            }

            // Windows cannot use a key that only exists in memory.
            using (certificate)
            {
                var content = certificate.Export(X509ContentType.Pkcs12);
#if NET9_0_OR_GREATER
                return X509CertificateLoader.LoadPkcs12(content, null);
#else
                return new X509Certificate2(content);
#endif
            }
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException)
        {
            var hint = keyFile is null ? " If the key is in another file, use --keyfile." : "";
            throw new InvalidOperationException($"The certificate '{certFile}' cannot be used: {ex.Message}{hint}");
        }
    }
}
