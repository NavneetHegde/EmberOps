namespace EmberOps.Redaction.Tests;

public sealed class RuleTests
{
    private static string Apply(IRedactionRule rule, string text) => rule.Apply(text, new PseudonymMap());

    [Fact]
    public void ConnectionString_DemoConfig_FullyRemoved()
    {
        const string demo = "\"Payments\": \"Server=sql-payments-01.contoso.local;Database=Payments;User Id=payments_app;Password=Sup3rS3cret!;TrustServerCertificate=True\"";

        var result = new Redactor(new PseudonymMap()).Redact(demo);

        Assert.Equal("\"Payments\": \"[REDACTED:connstr]\"", result.Text);
        Assert.DoesNotContain("Sup3rS3cret", result.Text);
        Assert.DoesNotContain("sql-payments-01", result.Text);
        Assert.Equal(1, result.Counts["connstr"]);
    }

    [Fact]
    public void ConnectionString_WithoutCredential_IsKept() =>
        Assert.Equal("Server=localhost;Database=Payments;Integrated Security=true",
            Apply(new ConnectionStringRule(), "Server=localhost;Database=Payments;Integrated Security=true"));

    [Theory]
    [InlineData("key sk-proj-abcdefghijklmnop1234 used", "key [REDACTED:token] used")]
    [InlineData("AKIAIOSFODNN7EXAMPLE", "[REDACTED:token]")]
    [InlineData("Authorization: Bearer abc.def-ghi_jkl123", "Authorization: Bearer [REDACTED:token]")]
    [InlineData("jwt eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0In0.SflKxwRJSMeKKF2QT4fwpM", "jwt [REDACTED:token]")]
    public void Token_Matches(string text, string expected) =>
        Assert.Equal(expected, Apply(new TokenRule(), text));

    [Theory]
    [InlineData("the skeleton key")]
    [InlineData("sk-ip this step")]
    [InlineData("AKIA is a prefix")]
    [InlineData("eyJ alone is not a JWT")]
    public void Token_NearMisses_AreKept(string text) =>
        Assert.Equal(text, Apply(new TokenRule(), text));

    [Theory]
    [InlineData("card 4111 1111 1111 1111 declined", "card [PAN:****1111] declined")]
    [InlineData("pan=5500-0000-0000-0004", "pan=[PAN:****0004]")]
    [InlineData("378282246310005", "[PAN:****0005]")]
    public void CardNumber_PassingLuhn_IsMasked(string text, string expected) =>
        Assert.Equal(expected, Apply(new CardNumberRule(), text));

    [Theory]
    [InlineData("order number 1234567812345678")] // 16 digits, fails Luhn
    [InlineData("2026-11-20 10:32:14.101 +00:00")]
    [InlineData("request 0HNA3K9Q1V7L2:00000047")]
    [InlineData("12345678901")]                  // too short
    public void CardNumber_NearMisses_AreKept(string text) =>
        Assert.Equal(text, Apply(new CardNumberRule(), text));

    [Theory]
    [InlineData("\"ClientSecret\": \"abc123\"", "\"ClientSecret\": \"[REDACTED:config]\"")]
    [InlineData("Auth:ApiKey = xyz789", "Auth:ApiKey = [REDACTED:config]")]
    [InlineData("password=hunter2;", "password=[REDACTED:config];")]
    public void ConfigSecret_Matches(string text, string expected) =>
        Assert.Equal(expected, Apply(new ConfigSecretRule(), text));

    [Theory]
    [InlineData("CancellationToken cancellationToken = default")]
    [InlineData("var token = GetToken();")]
    [InlineData("\"CacheKeyPrefix\": \"merchants\"")]
    public void ConfigSecret_CodeAndHarmlessKeys_AreKept(string text) =>
        Assert.Equal(text, Apply(new ConfigSecretRule(), text));

    [Theory]
    [InlineData("+1 425 555 0142")]
    [InlineData("(425) 555-0142")]
    [InlineData("425-555-0142")]
    public void Phone_Matches(string text) =>
        Assert.Equal("[PHONE:1]", Apply(new PhoneRule(), text));

    [Theory]
    [InlineData("2026-11-20")]
    [InlineData("10.32.14")]
    [InlineData("host 192.168.100.200")]
    [InlineData("Transaction 7852 marked completed")]
    public void Phone_NearMisses_AreKept(string text) =>
        Assert.Equal(text, Apply(new PhoneRule(), text));

    [Fact]
    public void Email_NearMiss_IsKept() =>
        Assert.Equal("user@localhost and @mentions", Apply(new EmailRule(), "user@localhost and @mentions"));

    [Fact]
    public void Luhn_KnownValues()
    {
        Assert.True(CardNumberRule.Luhn("4111111111111111"));
        Assert.False(CardNumberRule.Luhn("4111111111111112"));
    }
}

public sealed class PseudonymMapTests
{
    [Fact]
    public void SameValue_SamePseudonym_AndReversible()
    {
        var redactor = new Redactor(new PseudonymMap());

        var result = redactor.Redact("From jane@contoso.com, cc bob@contoso.com, reply to JANE@contoso.com");

        Assert.Equal("From [EMAIL:1], cc [EMAIL:2], reply to [EMAIL:1]", result.Text);
        Assert.Equal(3, result.Counts["email"]);
        Assert.Equal("jane@contoso.com", redactor.Map.Reverse("[EMAIL:1]"));
        Assert.Equal("From jane@contoso.com, cc bob@contoso.com, reply to jane@contoso.com", redactor.Map.Restore(result.Text));
    }

    [Fact]
    public void SaveAndLoad_KeepsNumbering()
    {
        var path = Path.Combine(Path.GetTempPath(), $"pseudonyms-{Guid.NewGuid():N}.json");
        try
        {
            var map = new PseudonymMap();
            map.Get("EMAIL", "a@x.com");
            map.Get("EMAIL", "b@x.com");
            map.Save(path);

            var loaded = PseudonymMap.Load(path);

            Assert.Equal("[EMAIL:2]", loaded.Get("EMAIL", "b@x.com"));
            Assert.Equal("[EMAIL:3]", loaded.Get("EMAIL", "c@x.com"));
            Assert.Equal("a@x.com", loaded.Reverse("[EMAIL:1]"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Restore_UnknownToken_IsLeftAlone() =>
        Assert.Equal("[EMAIL:9] and [PAN:****1111]", new PseudonymMap().Restore("[EMAIL:9] and [PAN:****1111]"));
}

public sealed class PathDenyListTests
{
    [Theory]
    [InlineData("src/Payments/Secrets/keys.json", "**/Secrets/**")]
    [InlineData("Secrets/keys.json", "**/Secrets/**")]
    [InlineData("certs/signing.pfx", "*.pfx")]
    [InlineData(@"src\Payments.Api\appsettings.Production.json", "appsettings.Production.json")]
    public void Denied(string path, string pattern) =>
        Assert.Equal(pattern, new PathDenyList().Match(path));

    [Theory]
    [InlineData("src/Payments/RefundProcessor.cs")]
    [InlineData("src/MySecrets/readme.md")]
    [InlineData("src/Payments.Api/appsettings.json")]
    public void Allowed(string path) =>
        Assert.Null(new PathDenyList().Match(path));
}
