using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace CompreiNoTopo.Domain.Services;

/// A second name for a value already published. It carries nothing new, so it stays out of the revision.
[AttributeUsage(AttributeTargets.Property)]
public sealed class NeutralNameAttribute : Attribute;

/// Names without a product in them, next to the ones that carry "rdb". The old ones stay for the clients that read them.
public static class NeutralNames
{
    // Keys of the estimate, blocker and exclusion counters. The counters keep the old key alone:
    // with both, whoever adds them up would count each reason twice.
    public static IReadOnlyDictionary<string, string> Signals { get; } = new Dictionary<string, string>
    {
        ["rdb_deferred"] = "fixed_income_deferred",
        ["rdb_curve"] = "unsupported_curve",
        ["rdb_gross_cdi"] = "contract_curve",
        ["rdb_excess_redemption"] = "curve_excess_redemption"
    };

    public static string Of(string name) => name switch
    {
        "portfolio_ex_rdb" => "portfolio_ex_deferred_fixed_income",
        "portfolio_including_rdb" => "portfolio_including_fixed_income",
        "daily_twr_with_rdb" => "daily_twr",
        _ => name
    };

    internal static JsonSerializerOptions Revision { get; } = new()
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver
        {
            Modifiers =
            {
                static type =>
                {
                    for (int i = type.Properties.Count - 1; i >= 0; i--)
                        if (type.Properties[i].AttributeProvider?.IsDefined(typeof(NeutralNameAttribute), false) == true)
                            type.Properties.RemoveAt(i);
                }
            }
        }
    };
}
