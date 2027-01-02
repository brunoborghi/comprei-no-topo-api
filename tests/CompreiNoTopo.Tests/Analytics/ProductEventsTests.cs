using System.Reflection;
using System.Text.Json;
using CompreiNoTopo.Application.Analytics;
using Xunit;

namespace CompreiNoTopo.Tests.Analytics;

/// The copy is of tool/analytics/server-events.json of the app. A new event of the server begins there.
public sealed class ProductEventsTests
{
    private static readonly JsonElement[] Catalogue = [.. JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "server-events.json")))
        .RootElement.GetProperty("events").EnumerateArray()];

    /// Every factory with every value of its closed lists. One that is added enters without a change here.
    private static List<ProductEvent> Every()
    {
        static object[] Values(ParameterInfo parameter) => parameter.ParameterType switch
        {
            { IsEnum: true } type => [.. Enum.GetValues(type).Cast<object>()],
            var type when type == typeof(bool) => [true, false],
            var type when type == typeof(TimeSpan) => [TimeSpan.FromMilliseconds(1234.9)],
            var type when type == typeof(Exception) => [new InvalidOperationException("R$ 10,00 em https://example.com")],
            var type when type == typeof(string) => [parameter.Name == "ticker" ? " test3 " : "account"],
            var type => throw new NotSupportedException(type.Name)
        };
        var events = new List<ProductEvent>();
        foreach (var factory in typeof(ProductEvents).GetMethods(BindingFlags.Public | BindingFlags.Static).Where(m => m.ReturnType == typeof(ProductEvent)))
        {
            IEnumerable<object[]> calls = [[]];
            foreach (var parameter in factory.GetParameters()) calls = [.. calls.SelectMany(c => Values(parameter).Select(v => (object[])[.. c, v]))];
            events.AddRange(calls.Select(c => Assert.IsType<ProductEvent>(factory.Invoke(null, c))));
        }
        return events;
    }

    [Fact]
    public void TheFactoriesAreTheCatalogue()
    {
        var made = Every().ToLookup(e => e.Name);
        Assert.Equal(Catalogue.Select(e => e.GetProperty("name").GetString()).Order(), made.Select(e => e.Key).Order());
        foreach (var entry in Catalogue)
        {
            var name = entry.GetProperty("name").GetString()!;
            var parameters = entry.GetProperty("params").EnumerateObject().ToDictionary(p => p.Name, p => p.Value);
            Assert.All(made[name], e =>
            {
                Assert.Equal(parameters.Keys.Order(), e.Parameters.Keys.Order());
                Assert.Equal(entry.GetProperty("userId").GetBoolean(), e.Account != null);
            });
            foreach (var (parameter, rule) in parameters)
            {
                var values = made[name].Select(e => e.Parameters[parameter]).Distinct().ToList();
                switch (rule.GetProperty("type").GetString())
                {
                    case "enum": Assert.Equal(rule.GetProperty("values").EnumerateArray().Select(v => v.GetString()).Order(), values.Cast<string>().Order()); break;
                    case "int": Assert.Equal([1234L], values); break;
                    case "ticker": Assert.Equal(["TEST3"], values); break;
                    case "id": Assert.Equal([nameof(InvalidOperationException)], values); break;
                    default: Assert.Fail($"{name}.{parameter}: tipo sem conferência"); break;
                }
            }
        }
    }

    [Fact]
    public void NobodyMakesAnEventWithAFreeName() => Assert.Empty(typeof(ProductEvent).GetConstructors());

    [Theory]
    [InlineData("comprar mais quando cair")]
    [InlineData("a@example.com")]
    [InlineData("TEST3\n")]
    [InlineData("")]
    public void WhatIsNotATickerDoesNotGoOut(string typed)
    {
        // The line break is trimmed, as the evaluation does.
        var made = ProductEvents.NoticeSent("account", NoticeKind.Price, typed, NoticeDelivery.Sent);
        Assert.Equal(typed.StartsWith("TEST3", StringComparison.Ordinal) ? "TEST3" : null, made?.Parameters["ticker"]);
    }

    [Fact]
    public void TheTextOfAnEventDoesNotTellTheAccount() =>
        Assert.DoesNotContain("account", ProductEvents.NoticeSent("account", NoticeKind.Price, "TEST3", NoticeDelivery.Sent)!.ToString());
}
