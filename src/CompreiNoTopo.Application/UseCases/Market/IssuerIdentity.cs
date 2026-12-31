namespace CompreiNoTopo.Application.UseCases.Market;

/// The company behind a share and the source that told it.
public sealed record IssuerIdentity(string? Cnpj, string Origin)
{
    public const string Pinned = "pinned", Official = "official", Provider = "brapi", Page = "page", Missing = "missing";

    /// The numbers checked by hand, the report already reconciled with CVM, brapi and, last, the scraped page.
    public static IssuerIdentity Of(string? pinned, string? official, string? provider, string? page) =>
        pinned is not null ? new(pinned, Pinned) : official is not null ? new(official, Official) :
        provider is not null ? new(provider, Provider) : page is not null ? new(page, Page) : new(null, Missing);

    /// Fourteen digits whose last two close the number.
    public static bool Valid(string cnpj)
    {
        var digits = cnpj.Where(char.IsAsciiDigit).Select(c => c - '0').ToArray();
        if (digits.Length != 14 || digits.Distinct().Count() == 1) return false;
        for (var length = 12; length <= 13; length++)
        {
            var sum = 0;
            for (var i = 0; i < length; i++)
                sum += digits[i] * (2 + (length - 1 - i) % 8);
            var remainder = sum % 11;
            if (digits[length] != (remainder < 2 ? 0 : 11 - remainder)) return false;
        }
        return true;
    }
}
