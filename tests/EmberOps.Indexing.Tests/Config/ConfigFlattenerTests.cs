using EmberOps.Indexing.Config;

namespace EmberOps.Indexing.Tests.Config;

public class ConfigFlattenerTests
{
    [Fact]
    public void Flatten_UsesIConfigurationKeysAndRedactsSensitiveOnes()
    {
        const string json = """
            {
              // comments are allowed in appsettings
              "ConnectionStrings": { "Payments": "Server=x;Password=hunter2" },
              "Payments": { "DuplicatePaymentCheck": false, "ConnectorMaxAttempts": 3 },
              "Hosts": [ "a", "b" ],
              "ApiToken": "abc"
            }
            """;

        var rows = ConfigFlattener.Flatten("appsettings.json", json).ToDictionary(r => r.Key);

        Assert.Null(rows["ConnectionStrings:Payments"].Value);
        Assert.True(rows["ConnectionStrings:Payments"].Redacted);
        Assert.True(rows["ApiToken"].Redacted);
        Assert.Equal("False", rows["Payments:DuplicatePaymentCheck"].Value);
        Assert.Equal("3", rows["Payments:ConnectorMaxAttempts"].Value);
        Assert.Equal("b", rows["Hosts:1"].Value);
        Assert.DoesNotContain(rows.Values, r => r.Value?.Contains("hunter2") == true);
    }
}
