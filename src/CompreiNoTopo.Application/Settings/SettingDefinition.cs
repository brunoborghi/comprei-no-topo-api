using System.Globalization;
using System.Text.RegularExpressions;

namespace CompreiNoTopo.Application.Settings;

public enum SettingType { Int, Bool, Decimal, Text, Choice, Time, List }

public enum SettingOrigin { Default, Env, Platform }

/// Why a value was refused. Min and Max are the accepted limits: of the number, or of how many items a list has.
public sealed record SettingError(string Key, string Code, decimal? Min = null, decimal? Max = null);

/// One key of the closed catalog. A value is held as int, bool, decimal, string or a list of strings.
public sealed record SettingDefinition(string Key, SettingType Type, object Default, string Group, bool Client = false)
{
    public decimal? Min { get; init; }
    public decimal? Max { get; init; }
    /// The variable of the deploy that is used when the platform has no value.
    public string? Env { get; init; }
    /// The variable turns the feature off with "1".
    public bool EnvDisables { get; init; }
    /// What is used when the variable is there and is not a number: never the contracted ceiling.
    public object? Unreadable { get; init; }
    /// Zero turns it off, below the minimum.
    public bool ZeroAllowed { get; init; }
    public IReadOnlyList<string>? Choices { get; init; }
    /// The form of a text, or of each item of a list.
    public Func<string, bool>? Format { get; init; }

    /// Takes a value in the plain form of the document: decimal, bool, string or a list. Null when it is accepted.
    public SettingError? Check(object? raw, out object value)
    {
        value = Default;
        switch (Type)
        {
            case SettingType.Bool:
                if (raw is not bool flag) return Refuse("wrong_type");
                value = flag;
                return null;
            case SettingType.Int or SettingType.Decimal:
                if (raw is not decimal number || Type == SettingType.Int && number != decimal.Truncate(number)) return Refuse("wrong_type");
                if (number != decimal.Round(number, 4)) return Refuse("bad_format");
                if (number < Min && !(ZeroAllowed && number == 0)) return Refuse("below_min");
                if (number > Max) return Refuse("above_max");
                value = Type == SettingType.Int ? (object)(int)number : number;
                return null;
            case SettingType.List:
                if (raw is not IReadOnlyList<object> items || items.Any(i => i is not string)) return Refuse("wrong_type");
                var list = items.Cast<string>().Distinct(StringComparer.Ordinal).ToArray();
                if (list.Length > Max) return Refuse("too_many");
                if (list.Length < Min) return Refuse("below_min");
                if (!list.All(Accepts)) return Refuse("bad_format");
                value = list;
                return null;
            default:
                if (raw is not string text) return Refuse("wrong_type");
                if (!Accepts(text)) return Refuse("bad_format");
                value = text;
                return null;
        }
    }

    /// A list of sources without the names that are not in Choices: one that no longer exists does not cancel the others.
    internal object Known(object raw, out bool ignored)
    {
        ignored = false;
        if (Type != SettingType.List || Choices is null || raw is not IReadOnlyList<object> items) return raw;
        var known = items.Where(i => i is not string name || Accepts(name)).ToArray();
        ignored = known.Length < items.Count;
        return known;
    }

    private bool Accepts(string text) => Choices?.Contains(text, StringComparer.Ordinal) ?? Format?.Invoke(text) ?? false;

    private SettingError Refuse(string code) => new(Key, code, Min, Max);

    /// The variable in the plain form, read with the tolerance the code already had. Null when it is not a value of this type.
    internal object? FromEnvironment(string text)
    {
        text = text.Trim();
        if (EnvDisables) return text != "1";
        return Type switch
        {
            SettingType.Bool => bool.TryParse(text, out var flag) ? flag : null,
            SettingType.Int => decimal.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null,
            SettingType.Choice => text.ToLowerInvariant(),
            SettingType.List => text.ToLowerInvariant().Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToArray<object>(),
            _ => text
        };
    }

    internal static bool Symbol(string text) => SymbolForm.IsMatch(text);
    internal static bool Model(string text) => ModelForm.IsMatch(text);
    internal static bool Clock(string text) => ClockForm.IsMatch(text);
    internal static bool NewsQuery(string text) => QueryForm.IsMatch(text) && !string.IsNullOrWhiteSpace(text);
    internal static bool Day(string text) => DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    // Not generated: the generated code reads a switch of the host, which this layer does not do.
    private static readonly Regex SymbolForm = new(@"^[A-Z0-9^=.\-]{1,16}\z", RegexOptions.CultureInvariant);
    private static readonly Regex ModelForm = new(@"^gemini-[a-z0-9.\-]{1,56}\z", RegexOptions.CultureInvariant);
    private static readonly Regex ClockForm = new(@"^([01][0-9]|2[0-3]):[0-5][0-9]\z", RegexOptions.CultureInvariant);
    private static readonly Regex QueryForm = new(@"^[\p{L}\p{N} \-]{1,80}\z", RegexOptions.CultureInvariant);
}
