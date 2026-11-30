using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace DigitalFortress.Web.Services;

/// <summary>
/// Service for managing subsite information
/// </summary>
public record DigitalFortressDetails(string Name)
{
    public string Description { get; init; } = string.Empty;

    public IEnumerable<SiteInfo> Sites { get; init; } = [];

    // @spec SITE-027 SITE-028
    public IReadOnlyList<string>? HomeNetworkCidrs
    {
        get;
        init
        {
            if (value is null)
            {
                field = null;
                return;
            }

            var ranges = value.ToArray();
            foreach (var range in ranges)
            {
                if (!IsValidCidr(range))
                {
                    throw new InvalidDataException($"Invalid homeNetworkCidrs entry '{range}': expected an IPv4 or IPv6 CIDR.");
                }
            }

            field = ranges;
        }
    }

    private static bool IsValidCidr(string? value)
    {
        if (value is null || value.Any(char.IsWhiteSpace))
        {
            return false;
        }

        var parts = value.Split('/');
        if (parts.Length != 2 || parts[0].Any(character => !char.IsAsciiHexDigit(character) && character is not (':' or '.')) ||
            !parts[1].All(char.IsAsciiDigit) ||
            !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var prefix) ||
            !IPAddress.TryParse(parts[0], out var address))
        {
            return false;
        }

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            return parts[1].Length <= 2 && prefix <= 32 && IsDottedDecimal(parts[0]);
        }

        return address.AddressFamily == AddressFamily.InterNetworkV6 && parts[1].Length <= 3 && prefix <= 128 &&
            (!parts[0].Contains('.') || IsDottedDecimal(parts[0][(parts[0].LastIndexOf(':') + 1)..]));
    }

    private static bool IsDottedDecimal(string address)
    {
        var octets = address.Split('.');
        return octets.Length == 4 && octets.All(octet =>
            octet.Length is >= 1 and <= 3 &&
            (octet.Length == 1 || octet[0] != '0') &&
            octet.All(char.IsAsciiDigit) &&
            byte.TryParse(octet, NumberStyles.None, CultureInfo.InvariantCulture, out _));
    }
}
