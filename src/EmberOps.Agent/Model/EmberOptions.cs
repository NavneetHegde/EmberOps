namespace EmberOps.Agent.Model;

/// <summary>
/// Connection settings for Muse Ember, bound from the <c>Ember</c> configuration section.
/// </summary>
/// <remarks>
/// The API key itself is never stored here or in any config file: only the name of the environment
/// variable that holds it. That way <c>appsettings.json</c> and <c>emberops.json</c> are always safe to commit.
/// </remarks>
public sealed class EmberOptions
{
    public const string SectionName = "Ember";

    /// <summary>Meta's OpenAI-compatible endpoint.</summary>
    public Uri Endpoint { get; set; } = new("https://api.meta.ai/v1");

    /// <summary>Model ID sent with every request.</summary>
    public string Model { get; set; } = "muse-ember-1.0";

    /// <summary>Name of the environment variable holding the API key.</summary>
    public string ApiKeyEnvVar { get; set; } = "MODEL_API_KEY";
}
