using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace CompreiNoTopo.Infrastructure.Market;

public static class LogoPolicy
{
    internal const int MaxBytes = 256 * 1024;

    internal static byte[]? Validate(string contentType, byte[] body)
    {
        if (body.Length is < 64 or > MaxBytes) return null;
        return contentType switch
        {
            "image/svg+xml" => Svg(body) is { Length: <= MaxBytes } clean ? clean : null,
            "image/png" when body is [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, ..] => body,
            "image/jpeg" when body is [0xff, 0xd8, 0xff, ..] => body,
            "image/webp" when body.AsSpan().StartsWith("RIFF"u8) && body.AsSpan(8).StartsWith("WEBP"u8) => body,
            _ => null
        };
    }

    private static bool Host(string host) => host is "assets.coincap.io" or "icons.brapi.dev"
        or "images.financialmodelingprep.com" or "www.google.com";

    internal static bool Allowed(Uri uri) => uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps &&
        uri.Port == 443 && uri.UserInfo.Length == 0 && Host(uri.IdnHost);

    private static readonly IPNetwork GlobalV6 = IPNetwork.Parse("2000::/3");
    private static readonly IPNetwork[] Reserved =
    [
        IPNetwork.Parse("0.0.0.0/8"), IPNetwork.Parse("10.0.0.0/8"), IPNetwork.Parse("100.64.0.0/10"),
        IPNetwork.Parse("127.0.0.0/8"), IPNetwork.Parse("169.254.0.0/16"), IPNetwork.Parse("172.16.0.0/12"),
        IPNetwork.Parse("192.0.0.0/24"), IPNetwork.Parse("192.0.2.0/24"), IPNetwork.Parse("192.88.99.0/24"),
        IPNetwork.Parse("192.168.0.0/16"), IPNetwork.Parse("198.18.0.0/15"), IPNetwork.Parse("198.51.100.0/24"),
        IPNetwork.Parse("203.0.113.0/24"), IPNetwork.Parse("224.0.0.0/3"),
        IPNetwork.Parse("2001::/23"), IPNetwork.Parse("2001:db8::/32"), IPNetwork.Parse("2002::/16"),
        IPNetwork.Parse("3fff::/20")
    ];

    internal static bool Public(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        return (address.AddressFamily == AddressFamily.InterNetwork || GlobalV6.Contains(address))
            && !Reserved.Any(network => network.Contains(address));
    }

    public static SocketsHttpHandler Transport() => new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false,
        ConnectCallback = async (context, ct) =>
        {
            var ep = context.DnsEndPoint;
            if (!Allowed(context.InitialRequestMessage.RequestUri!) || ep.Port != 443 || !Host(ep.Host))
                throw new HttpRequestException("Destino de imagem não autorizado.");
            // Bind the socket to the checked addresses. No second DNS resolution.
            var addresses = await Dns.GetHostAddressesAsync(ep.Host, ct);
            if (addresses.Length == 0 || !addresses.All(Public))
                throw new HttpRequestException("Endereço de imagem não autorizado.");
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(addresses, ep.Port, ct);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch { socket.Dispose(); throw; }
        }
    };

    internal static byte[]? Svg(byte[] bytes)
    {
        try
        {
            using var reader = XmlReader.Create(new MemoryStream(bytes), new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = MaxBytes
            });
            var doc = XDocument.Load(reader);
            if (doc.Root is not { } root || root.Name.LocalName != "svg" ||
                root.Name.NamespaceName is not ("" or "http://www.w3.org/2000/svg")) return null;
            foreach (var el in root.DescendantsAndSelf())
            {
                if (el.Name.Namespace != root.Name.Namespace || el.Name.LocalName is not
                    ("svg" or "g" or "defs" or "title" or "desc" or "rect" or "circle" or "ellipse" or "path"
                    or "polygon" or "polyline" or "line" or "clipPath" or "linearGradient" or "radialGradient"
                    or "stop" or "mask" or "text" or "tspan" or "use" or "symbol")) return null;
                if (el.Nodes().Any(x => x is XProcessingInstruction)) return null;
                foreach (var attr in el.Attributes())
                {
                    if (attr.IsNamespaceDeclaration) continue;
                    var name = attr.Name.LocalName.ToLowerInvariant();
                    var value = string.Concat(attr.Value.Where(c => !char.IsWhiteSpace(c))).ToLowerInvariant();
                    if (name.StartsWith("on", StringComparison.Ordinal) || name is "base" or "src"
                        || name == "href" && !value.StartsWith('#')
                        || value.Contains("javascript:") || value.Contains("data:") || value.Contains('\\')
                        || value.Contains('@') || value.Contains("/*") || value.Contains("image-set(")
                        || value.Contains("image(")
                        || value.Replace("url(#", "").Contains("url(")) return null;
                }
            }
            if (root.Attribute("viewBox") == null && Dimension("width") is double w && Dimension("height") is double h)
                root.SetAttributeValue("viewBox", FormattableString.Invariant($"0 0 {w} {h}"));
            return Encoding.UTF8.GetBytes(root.ToString(SaveOptions.DisableFormatting));

            double? Dimension(string name) => double.TryParse(root.Attribute(name)?.Value, NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var n) && double.IsFinite(n) && n > 0 ? n : null;
        }
        catch (XmlException) { return null; }
    }
}
