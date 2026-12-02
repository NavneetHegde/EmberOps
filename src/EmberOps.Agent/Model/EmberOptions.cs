using EmberOps.Agent.Budget;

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

    /// <summary>
    /// The models a person may pick for one run (the Web app's model list). Empty means only <see cref="Model"/>.
    /// A model without its own <see cref="ModelChoice.Pricing"/> is billed at the <c>Pricing</c> section's rates.
    /// </summary>
    /// <remarks>Starts empty: configuration binding appends to a list, so defaults here would always be in it.</remarks>
    public List<ModelChoice> Models { get; set; } = [];

    /// <summary>What can be picked: <see cref="Models"/>, with the default <see cref="Model"/> first if it isn't listed.</summary>
    public IReadOnlyList<ModelChoice> Choices()
    {
        var listed = Models.Where(m => !string.IsNullOrWhiteSpace(m.Id)).ToList();
        return listed.Any(m => IsSame(m.Id, Model)) ? listed : [new ModelChoice { Id = Model }, .. listed];
    }

    /// <summary>The choice with this ID, or null when it isn't allowed. Null or empty means the default model.</summary>
    public ModelChoice? Find(string? modelId) =>
        Choices().FirstOrDefault(m => IsSame(m.Id, string.IsNullOrWhiteSpace(modelId) ? Model : modelId));

    /// <summary>The rates for a model: its own if it has them, else <paramref name="fallback"/> (the <c>Pricing</c> section).</summary>
    public PricingOptions PricingFor(string? modelId, PricingOptions fallback) => Find(modelId)?.Pricing ?? fallback;

    public bool IsDefault(string? modelId) => string.IsNullOrWhiteSpace(modelId) || IsSame(modelId, Model);

    private static bool IsSame(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}

/// <summary>One entry of <c>Ember:Models</c>.</summary>
public sealed class ModelChoice
{
    /// <summary>The model ID sent to the API.</summary>
    public string Id { get; set; } = "";

    /// <summary>Shown in the model list instead of the ID.</summary>
    public string? Label { get; set; }

    /// <summary>This model's rates per million tokens. Null uses the <c>Pricing</c> section.</summary>
    public PricingOptions? Pricing { get; set; }
}
