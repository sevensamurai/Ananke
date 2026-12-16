using Ananke.Abstractions.Agents;

namespace Ananke.Orchestration.Agents.Routing;

/// <summary>
/// A model profile template without an <see cref="IAgentModel"/> instance or pricing.
/// Contains stable metadata (capabilities, context limits, intelligence/speed tiers)
/// that does not change after a model's release.
/// <para>
/// Bind to a live model via <see cref="ToProfile(IAgentModel, ModelCostRates)"/> to create
/// a complete <see cref="ModelProfile"/> for use with <see cref="CapabilityModelRouter"/>.
/// </para>
/// </summary>
/// <example>
/// <code>
/// // With explicit pricing
/// var profile = ModelCatalog.OpenAI.Gpt4_1Mini
///     .ToProfile(myModel, new ModelCostRates(0.0004m, 0.0016m));
///
/// // Zero-cost local model
/// var local = ModelCatalog.Meta.Llama3_2_3B
///     .ToProfile(ollamaModel, ModelCostRates.Zero);
/// </code>
/// </example>
public sealed record ModelProfileTemplate
{
    /// <summary>Canonical model name (e.g. "gpt-4.1-mini").</summary>
    public required string Name { get; init; }

    /// <summary>Capability flags this model supports.</summary>
    public ModelCapability Capabilities { get; init; }

    /// <summary>Intelligence tier (1–5).</summary>
    public int IntelligenceTier { get; init; } = 1;

    /// <summary>Maximum context window in tokens.</summary>
    public int MaxContextTokens { get; init; }

    /// <summary>Speed tier (1–5).</summary>
    public int SpeedTier { get; init; } = 1;

    /// <summary>Lifecycle stage of this template. Carried into <see cref="ToProfile(IAgentModel, ModelCostRates)"/>.</summary>
    public ModelStatus Status { get; init; } = ModelStatus.Current;

    /// <summary>Recommended replacement model name when <see cref="Status"/> is not <see cref="ModelStatus.Current"/>.</summary>
    public string? ReplacedBy { get; init; }

    /// <summary>
    /// Descriptive facts — size, self-hostability, licence, family. Carried into
    /// <see cref="ToProfile(IAgentModel, ModelCostRates)"/>.
    /// </summary>
    /// <remarks>
    /// Best-effort, like the rest of this template: written from current published knowledge and
    /// overridable at the call site. Unlike the capability metadata, these facets do not change with
    /// quantization or serving runtime, so they are the part of a template most likely to stay true.
    /// </remarks>
    public ModelClassification Classification { get; init; } = ModelClassification.Unspecified;

    /// <summary>
    /// What the provider charges for an input token read from its prompt cache, as a multiple of its input rate, or
    /// <see langword="null"/> when the catalog records none.
    /// </summary>
    public decimal? CachedInputRateMultiplier { get; init; }

    /// <summary>
    /// What the provider charges for an input token written to its prompt cache, as a multiple of its input rate, or
    /// <see langword="null"/> when the catalog records none.
    /// </summary>
    public decimal? CacheWriteRateMultiplier { get; init; }

    /// <summary>
    /// <paramref name="rates"/> with this model's cache rates, worked out from its input rate by
    /// <see cref="CachedInputRateMultiplier"/> and <see cref="CacheWriteRateMultiplier"/>. A cache rate
    /// <paramref name="rates"/> already sets is kept.
    /// </summary>
    /// <example>
    /// <code>
    /// var rates = ModelCatalog.Anthropic.ClaudeOpus5_5.WithCacheRates(ModelCostRates.PerMillion(input: 4m, output: 20m));
    /// </code>
    /// </example>
    public ModelCostRates WithCacheRates(ModelCostRates rates)
    {
        ArgumentNullException.ThrowIfNull(rates);
        return rates with
        {
            CostPer1KCachedInputTokens = rates.CostPer1KCachedInputTokens ?? rates.CostPer1KInputTokens * CachedInputRateMultiplier,
            CostPer1KCacheWriteTokens = rates.CostPer1KCacheWriteTokens ?? rates.CostPer1KInputTokens * CacheWriteRateMultiplier
        };
    }

    /// <summary>
    /// Creates a complete <see cref="ModelProfile"/> by binding this template
    /// to a live <paramref name="model"/> instance with explicit cost <paramref name="rates"/>.
    /// Use <see cref="ModelCostRates.Zero"/> for local / self-hosted models.
    /// </summary>
    public ModelProfile ToProfile(IAgentModel model, ModelCostRates rates)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(rates);
        return new ModelProfile
        {
            Name = Name,
            Model = model,
            Capabilities = Capabilities,
            IntelligenceTier = IntelligenceTier,
            CostPer1KTokens = (rates.CostPer1KInputTokens + rates.CostPer1KOutputTokens) / 2m,
            CostPer1KInputTokens = rates.CostPer1KInputTokens,
            CostPer1KOutputTokens = rates.CostPer1KOutputTokens,
            CostPer1KCachedInputTokens = rates.CostPer1KCachedInputTokens,
            CostPer1KCacheWriteTokens = rates.CostPer1KCacheWriteTokens,
            MaxContextTokens = MaxContextTokens,
            SpeedTier = SpeedTier,
            Status = Status,
            ReplacedBy = ReplacedBy,
            Classification = Classification
        };
    }

    /// <summary>
    /// Creates a <see cref="ModelProfile"/> for a zero-cost local or self-hosted model
    /// (Ollama, llama.cpp, vLLM). Shorthand for <c>ToProfile(model, ModelCostRates.Zero)</c>.
    /// </summary>
    public ModelProfile ToProfile(IAgentModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        return ToProfile(model, ModelCostRates.Zero);
    }
}

/// <summary>
/// Registry of well-known commercial and open-weight model metadata.
/// <para>
/// Templates contain <b>stable</b> model characteristics — capabilities, context limits,
/// intelligence tiers, and speed tiers — that do not change after a model's release.
/// <b>Pricing is intentionally excluded</b> because it changes frequently; supply your
/// current rates via <see cref="ModelProfileTemplate.ToProfile(IAgentModel, ModelCostRates)"/>.
/// What a template records of price is how a provider's prompt-cache tokens are priced against its input rate
/// (<see cref="ModelProfileTemplate.WithCacheRates"/>).
/// </para>
/// </summary>
/// <example>
/// <code>
/// var router = new CapabilityModelRouter(RoutingStrategy.CheapestFit)
///     .AddModel(ModelCatalog.OpenAI.Gpt4_1Mini
///         .ToProfile(miniModel, new ModelCostRates(0.0004m, 0.0016m)))
///     .AddModel(ModelCatalog.OpenAI.Gpt4_1
///         .ToProfile(fullModel, new ModelCostRates(0.002m, 0.008m)))
///     .AddModel(ModelCatalog.Meta.Llama3_2_3B
///         .ToProfile(ollamaModel));  // zero cost
/// </code>
/// </example>
public static class ModelCatalog
{
    /// <summary>
    /// Looks up a well-known model by canonical name (case-insensitive).
    /// Returns <see langword="null"/> if the model is not in the catalog.
    /// </summary>
    public static ModelProfileTemplate? TryGet(string modelName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelName);
        return All.FirstOrDefault(t =>
            string.Equals(t.Name, modelName, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>All registered model templates.</summary>
    public static IReadOnlyList<ModelProfileTemplate> All { get; } =
    [
        // OpenAI
        OpenAI.Gpt4_1, OpenAI.Gpt4_1Mini,
        OpenAI.O3,
        OpenAI.Gpt4o, OpenAI.Gpt4oMini,
        OpenAI.Gpt5, OpenAI.Gpt5Mini, OpenAI.Gpt5Nano, OpenAI.Gpt52,
        OpenAI.Gpt54, OpenAI.Gpt54Mini, OpenAI.Gpt54Nano, OpenAI.Gpt55,
        OpenAI.Gpt56Sol, OpenAI.Gpt56Terra, OpenAI.Gpt56Luna,
        OpenAI.Gpt6Sol, OpenAI.Gpt6Luna, OpenAI.Gpt6Astra,
        OpenAI.Gpt61Sol, OpenAI.Gpt61Terra, OpenAI.Gpt62Sol, OpenAI.Gpt62Astra,

        // Anthropic
        Anthropic.ClaudeOpus4_8, Anthropic.ClaudeSonnet4_6, Anthropic.ClaudeHaiku4_5,
        Anthropic.ClaudeSonnet5, Anthropic.ClaudeOpus5, Anthropic.ClaudeFable5,
        Anthropic.ClaudeSonnet5_5, Anthropic.ClaudeOpus5_5, Anthropic.ClaudeFable5_1,
        Anthropic.ClaudeHaiku5_5, Anthropic.ClaudeFable5_2,

        // Google
        Google.Gemini3_1Pro,
        Google.Gemini2_5Pro, Google.Gemini2_5Flash,
        Google.Gemini3_5Flash, Google.Gemini3_1FlashLite,
        Google.Gemini3_6Flash, Google.Gemini3_7Flash, Google.Gemini3_5FlashLite,
        Google.Gemini3_8Flash, Google.Gemini4Carbon, Google.Gemini4Argon, Google.Gemini4Hydrogen,
        Google.Gemma4,

        // Meta (open-weight — self-hosted)
        Meta.Llama4Scout, Meta.Llama4Maverick,
        Meta.Llama3_3_70B, Meta.Llama3_2_3B, Meta.Llama3_2_1B,

        // Mistral
        Mistral.Large, Mistral.Small, Mistral.Nemo,
        Mistral.Ministral3B, Mistral.Ministral8B,

        // DeepSeek
        DeepSeek.V3, DeepSeek.R1,

        // Microsoft (open-weight — self-hosted)
        Microsoft.Phi4Mini, Microsoft.Phi4,

        // Alibaba (open-weight — self-hosted)
        Alibaba.Qwen3_0_6B, Alibaba.Qwen3_4B, Alibaba.Qwen3_8B
    ];

    /// <summary>
    /// Templates for models small enough to serve on ordinary hardware —
    /// <see cref="ModelSizeClass.Micro"/> or <see cref="ModelSizeClass.Small"/>.
    /// </summary>
    /// <remarks>
    /// Size is not a capability and this does not filter on one: a small model may still be the
    /// right choice for classification or routing hops, and a large one may be unusable to you for
    /// reasons that have nothing to do with what it can do. Compose with
    /// <see cref="ModelClassification.Weights"/> when what you actually mean is "runnable here".
    /// </remarks>
    public static IReadOnlyList<ModelProfileTemplate> SmallModels { get; } =
        [.. All.Where(t => t.Classification.SizeClass is ModelSizeClass.Micro or ModelSizeClass.Small)];

    /// <summary>
    /// Templates whose weights are published under the given SPDX licence identifier, matched
    /// case-insensitively.
    /// </summary>
    /// <remarks>
    /// Returns nothing for a licence with no SPDX identifier — the Llama Community Licence and the
    /// Gemma Terms of Use among them. That is deliberate rather than a gap: those models are
    /// findable through <see cref="ModelClassification.Weights"/>, and inventing identifiers for
    /// them would make a policy written against this method quietly wrong.
    /// </remarks>
    /// <param name="spdx">SPDX identifier, e.g. <c>"apache-2.0"</c> or <c>"mit"</c>.</param>
    public static IReadOnlyList<ModelProfileTemplate> LicensedUnder(string spdx)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(spdx);
        return [.. All.Where(t =>
            string.Equals(t.Classification.LicenseSpdx, spdx, StringComparison.OrdinalIgnoreCase))];
    }

    // ─────────────────────────────────────────────────────────────
    //  Capability shorthands
    // ─────────────────────────────────────────────────────────────

    private const ModelCapability TextBase =
        ModelCapability.TextGeneration;

    private const ModelCapability ChatModel =
        TextBase | ModelCapability.StructuredOutput | ModelCapability.ToolCalling;

    private const ModelCapability FullModel =
        ChatModel | ModelCapability.CodeGeneration | ModelCapability.LargeContext;

    private const ModelCapability FrontierModel =
        FullModel | ModelCapability.Reasoning | ModelCapability.Vision;

    /// <summary>
    /// Builds a template with its <see cref="ModelProfileTemplate.Status"/> and
    /// <see cref="ModelProfileTemplate.ReplacedBy"/> looked up from
    /// <see cref="ModelLifecycleData"/> by <paramref name="name"/> — the same
    /// single-source-of-truth data <c>Ananke.Design.ModelCatalog</c> and the <c>ANNKE002</c>
    /// analyzer read, so a template's lifecycle can't drift from theirs by hand-editing one and
    /// not the others. A <paramref name="name"/> absent from the data is
    /// <see cref="ModelStatus.Current"/>.
    /// </summary>
    private static ModelProfileTemplate CreateTemplate(
        string name, ModelCapability capabilities, int intelligenceTier, int maxContextTokens, int speedTier,
        string family)
    {
        var (status, replacedBy) = ModelLifecycleData.Entries.TryGetValue(name, out var entry)
            ? (entry.Status, entry.ReplacedBy)
            : (ModelStatus.Current, null);

        return new ModelProfileTemplate
        {
            Name = name,
            Capabilities = capabilities,
            IntelligenceTier = intelligenceTier,
            MaxContextTokens = maxContextTokens,
            SpeedTier = speedTier,
            Status = status,
            ReplacedBy = replacedBy,

            // Every model built through here is a hosted, proprietary one: there are no weights to
            // obtain, no licence to record, and no published parameter count. That is a statement,
            // not a gap — it is what makes "which of these could we self-host?" answerable.
            Classification = ModelClassification.ApiOnly(family)
        };
    }

    // ─────────────────────────────────────────────────────────────
    //  OpenAI
    // ─────────────────────────────────────────────────────────────

    /// <summary>OpenAI model templates (capabilities and context only — no pricing).</summary>
    public static class OpenAI
    {
        // This catalog must keep resolving deprecated model constants for its own Name
        // assignments below — ANNKE001 is expected and intentional here, not a call site to fix.
#pragma warning disable ANNKE001

        /// <summary>GPT-4.1 — flagship model with 1M context.</summary>
        public static ModelProfileTemplate Gpt4_1 { get; } =
            CreateTemplate(Models.OpenAI.Gpt41, FrontierModel, intelligenceTier: 4, maxContextTokens: 1_047_576, speedTier: 3, family: "gpt");

        /// <summary>GPT-4.1 Mini — balanced cost/performance.</summary>
        public static ModelProfileTemplate Gpt4_1Mini { get; } =
            CreateTemplate(Models.OpenAI.Gpt41Mini, FullModel | ModelCapability.Vision, intelligenceTier: 3, maxContextTokens: 1_047_576, speedTier: 4, family: "gpt");

        /// <summary>o3 — frontier reasoning model.</summary>
        public static ModelProfileTemplate O3 { get; } =
            CreateTemplate(Models.OpenAI.O3, FrontierModel | ModelCapability.ReasoningEffort, intelligenceTier: 5, maxContextTokens: 200_000, speedTier: 1, family: "o");

        /// <summary>GPT-4o — prior-gen frontier model.</summary>
        public static ModelProfileTemplate Gpt4o { get; } =
            CreateTemplate(Models.OpenAI.Gpt4o, FrontierModel | ModelCapability.AudioInput, intelligenceTier: 4, maxContextTokens: 128_000, speedTier: 3, family: "gpt");

        /// <summary>GPT-4o Mini — prior-gen compact model.</summary>
        public static ModelProfileTemplate Gpt4oMini { get; } =
            CreateTemplate(Models.OpenAI.Gpt4oMini, FullModel | ModelCapability.Vision, intelligenceTier: 2, maxContextTokens: 128_000, speedTier: 4, family: "gpt");

        /// <summary>GPT-5 — prior-gen reasoning and coding model.</summary>
        public static ModelProfileTemplate Gpt5 { get; } =
            CreateTemplate(Models.OpenAI.Gpt5, FrontierModel | ModelCapability.ReasoningEffort, intelligenceTier: 4, maxContextTokens: 400_000, speedTier: 3, family: "gpt");

        /// <summary>GPT-5 Mini — prior-gen fast, cost-efficient reasoning.</summary>
        public static ModelProfileTemplate Gpt5Mini { get; } =
            CreateTemplate(Models.OpenAI.Gpt5Mini, FullModel | ModelCapability.Reasoning | ModelCapability.ReasoningEffort, intelligenceTier: 3, maxContextTokens: 400_000, speedTier: 4, family: "gpt");

        /// <summary>GPT-5 Nano — prior-gen smallest, cheapest.</summary>
        public static ModelProfileTemplate Gpt5Nano { get; } =
            CreateTemplate(Models.OpenAI.Gpt5Nano, FullModel | ModelCapability.Reasoning | ModelCapability.ReasoningEffort, intelligenceTier: 2, maxContextTokens: 400_000, speedTier: 5, family: "gpt");

        /// <summary>GPT-5.2 — prior-gen incremental update over GPT-5.</summary>
        public static ModelProfileTemplate Gpt52 { get; } =
            CreateTemplate(Models.OpenAI.Gpt52, FrontierModel | ModelCapability.ReasoningEffort, intelligenceTier: 4, maxContextTokens: 400_000, speedTier: 3, family: "gpt");

        /// <summary>GPT-5.4 — legacy, 1M-class context.</summary>
        public static ModelProfileTemplate Gpt54 { get; } =
            CreateTemplate(Models.OpenAI.Gpt54, FrontierModel | ModelCapability.ReasoningEffort, intelligenceTier: 5, maxContextTokens: 1_050_000, speedTier: 2, family: "gpt");

        /// <summary>GPT-5.4 Mini — legacy, fast distillation of GPT-5.4.</summary>
        public static ModelProfileTemplate Gpt54Mini { get; } =
            CreateTemplate(Models.OpenAI.Gpt54Mini, FullModel | ModelCapability.Reasoning | ModelCapability.ReasoningEffort, intelligenceTier: 4, maxContextTokens: 400_000, speedTier: 4, family: "gpt");

        /// <summary>GPT-5.4 Nano — deprecated, fastest, cheapest of the 5.4 line.</summary>
        public static ModelProfileTemplate Gpt54Nano { get; } =
            CreateTemplate(Models.OpenAI.Gpt54Nano, FullModel | ModelCapability.Reasoning | ModelCapability.ReasoningEffort, intelligenceTier: 3, maxContextTokens: 400_000, speedTier: 5, family: "gpt");

        /// <summary>GPT-5.5 — legacy flagship for complex reasoning and coding.</summary>
        public static ModelProfileTemplate Gpt55 { get; } =
            CreateTemplate(Models.OpenAI.Gpt55, FrontierModel | ModelCapability.ReasoningEffort, intelligenceTier: 5, maxContextTokens: 1_000_000, speedTier: 2, family: "gpt");

        /// <summary>GPT-5.6 Sol — current-gen flagship: frontier reasoning for coding, research, and agentic/computer-use work, 1.05M-class context.</summary>
        public static ModelProfileTemplate Gpt56Sol { get; } =
            CreateTemplate(Models.OpenAI.Gpt56Sol, FrontierModel | ModelCapability.ReasoningEffort, intelligenceTier: 5, maxContextTokens: 1_050_000, speedTier: 2, family: "gpt");

        /// <summary>GPT-5.6 Terra — current-gen, balances capability and cost (mini-tier equivalent).</summary>
        public static ModelProfileTemplate Gpt56Terra { get; } =
            CreateTemplate(Models.OpenAI.Gpt56Terra, FullModel | ModelCapability.Reasoning | ModelCapability.ReasoningEffort, intelligenceTier: 4, maxContextTokens: 1_050_000, speedTier: 4, family: "gpt");

        /// <summary>GPT-5.6 Luna — current-gen fastest, lowest-cost of the 5.6 line (nano-tier equivalent).</summary>
        public static ModelProfileTemplate Gpt56Luna { get; } =
            CreateTemplate(Models.OpenAI.Gpt56Luna, FullModel | ModelCapability.Reasoning | ModelCapability.ReasoningEffort, intelligenceTier: 3, maxContextTokens: 1_050_000, speedTier: 5, family: "gpt");

        // The GPT-6 line: windows as OpenAI reports them (1.05M in, 128K out). Capabilities and tiers
        // follow the matching GPT-5.6 tier (Sol, Terra, Luna), with Astra as the flagship.

        /// <summary>GPT-6 Sol — frontier reasoning, 1.05M context, 128K output.</summary>
        public static ModelProfileTemplate Gpt6Sol { get; } =
            CreateTemplate(Models.OpenAI.Gpt6Sol, FrontierModel | ModelCapability.ReasoningEffort, intelligenceTier: 5, maxContextTokens: 1_050_000, speedTier: 2, family: "gpt");

        /// <summary>GPT-6 Luna — fastest, lowest-cost of the GPT-6 line, 1.05M context, 128K output.</summary>
        public static ModelProfileTemplate Gpt6Luna { get; } =
            CreateTemplate(Models.OpenAI.Gpt6Luna, FullModel | ModelCapability.Reasoning | ModelCapability.ReasoningEffort, intelligenceTier: 3, maxContextTokens: 1_050_000, speedTier: 5, family: "gpt");

        /// <summary>GPT-6 Astra — flagship of the first GPT-6 release, 1.05M context, 128K output.</summary>
        public static ModelProfileTemplate Gpt6Astra { get; } =
            CreateTemplate(Models.OpenAI.Gpt6Astra, FrontierModel | ModelCapability.ReasoningEffort, intelligenceTier: 5, maxContextTokens: 1_050_000, speedTier: 1, family: "gpt");

        /// <summary>GPT-6.1 Sol — frontier reasoning, 1.05M context, 128K output.</summary>
        public static ModelProfileTemplate Gpt61Sol { get; } =
            CreateTemplate(Models.OpenAI.Gpt61Sol, FrontierModel | ModelCapability.ReasoningEffort, intelligenceTier: 5, maxContextTokens: 1_050_000, speedTier: 2, family: "gpt");

        /// <summary>GPT-6.1 Terra — balances capability and cost, 1.05M context, 128K output.</summary>
        public static ModelProfileTemplate Gpt61Terra { get; } =
            CreateTemplate(Models.OpenAI.Gpt61Terra, FullModel | ModelCapability.Reasoning | ModelCapability.ReasoningEffort, intelligenceTier: 4, maxContextTokens: 1_050_000, speedTier: 4, family: "gpt");

        /// <summary>GPT-6.2 Sol — balances intelligence and cost at the frontier, 1.05M context, 128K output.</summary>
        public static ModelProfileTemplate Gpt62Sol { get; } =
            CreateTemplate(Models.OpenAI.Gpt62Sol, FrontierModel | ModelCapability.ReasoningEffort, intelligenceTier: 5, maxContextTokens: 1_050_000, speedTier: 2, family: "gpt");

        /// <summary>GPT-6.2 Astra — OpenAI's flagship, 1.05M context, 128K output.</summary>
        public static ModelProfileTemplate Gpt62Astra { get; } =
            CreateTemplate(Models.OpenAI.Gpt62Astra, FrontierModel | ModelCapability.ReasoningEffort, intelligenceTier: 5, maxContextTokens: 1_050_000, speedTier: 1, family: "gpt");

#pragma warning restore ANNKE001

    }

    // ─────────────────────────────────────────────────────────────
    //  Anthropic
    // ─────────────────────────────────────────────────────────────

    /// <summary>Anthropic Claude model templates.</summary>
    public static class Anthropic
    {
        // Claude4Sonnet/Claude4Opus (claude-sonnet-4/claude-opus-4, backed by the sole snapshot
        // claude-*-4-20250514, retired 2026-06-15), Claude3_7Sonnet (claude-3-7-sonnet-20250219,
        // retired 2026-02-19), and Claude3_5Haiku (claude-3-5-haiku-20241022, retired 2026-02-19)
        // were removed — the provider no longer serves these. See
        // docs/reference/model-deprecations.md.

        // This catalog must keep resolving deprecated model constants for its own Name
        // assignments below — ANNKE001 is expected and intentional here, not a call site to fix.
#pragma warning disable ANNKE001

        /// <summary>Claude Opus 4.8 — prior-generation frontier reasoning model.</summary>
        public static ModelProfileTemplate ClaudeOpus4_8 { get; } =
            Caching(CreateTemplate(Models.Anthropic.Opus48, FrontierModel | ModelCapability.ReasoningEffort, intelligenceTier: 5, maxContextTokens: 1_000_000, speedTier: 2, family: "claude"), read: 0.1m);

        /// <summary>Claude Sonnet 4.6 — prior-generation balanced frontier model.</summary>
        public static ModelProfileTemplate ClaudeSonnet4_6 { get; } =
            Caching(CreateTemplate(Models.Anthropic.Sonnet46, FrontierModel | ModelCapability.ReasoningEffort, intelligenceTier: 4, maxContextTokens: 1_000_000, speedTier: 3, family: "claude"), read: 0.1m);

        /// <summary>Claude Haiku 4.5 — legacy fast model (no Reasoning, by design; refuses an effort setting).</summary>
        public static ModelProfileTemplate ClaudeHaiku4_5 { get; } =
            Caching(CreateTemplate(Models.Anthropic.Haiku45, FullModel | ModelCapability.Vision, intelligenceTier: 3, maxContextTokens: 200_000, speedTier: 5, family: "claude"), read: 0.1m);

        /// <summary>Claude Sonnet 5 — legacy balanced frontier model.</summary>
        public static ModelProfileTemplate ClaudeSonnet5 { get; } =
            Caching(CreateTemplate(Models.Anthropic.Sonnet5, FrontierModel | ModelCapability.ReasoningEffort, intelligenceTier: 4, maxContextTokens: 1_000_000, speedTier: 3, family: "claude"), read: 0.1m);

        /// <summary>Claude Opus 5 — legacy, complex agentic coding and enterprise work.</summary>
        public static ModelProfileTemplate ClaudeOpus5 { get; } =
            Caching(CreateTemplate(Models.Anthropic.Opus5, FrontierModel | ModelCapability.ReasoningEffort, intelligenceTier: 5, maxContextTokens: 1_000_000, speedTier: 2, family: "claude"), read: 0.1m);

        /// <summary>Claude Fable 5 — legacy Mythos-class frontier model, complex reasoning.</summary>
        public static ModelProfileTemplate ClaudeFable5 { get; } =
            Caching(CreateTemplate(Models.Anthropic.Fable5, FrontierModel | ModelCapability.ReasoningEffort, intelligenceTier: 5, maxContextTokens: 1_000_000, speedTier: 2, family: "claude"), read: 0.1m);

        /// <summary>Claude Sonnet 5.5 — current generation, the best combination of speed and intelligence.</summary>
        public static ModelProfileTemplate ClaudeSonnet5_5 { get; } =
            Caching(CreateTemplate(Models.Anthropic.Sonnet55, FrontierModel | ModelCapability.ReasoningEffort, intelligenceTier: 4, maxContextTokens: 1_000_000, speedTier: 3, family: "claude"), read: 0.05m);

        /// <summary>Claude Opus 5.5 — current generation, long-running agentic coding and knowledge work.</summary>
        public static ModelProfileTemplate ClaudeOpus5_5 { get; } =
            Caching(CreateTemplate(Models.Anthropic.Opus55, FrontierModel | ModelCapability.ReasoningEffort, intelligenceTier: 5, maxContextTokens: 1_000_000, speedTier: 2, family: "claude"), read: 0.05m);

        /// <summary>Claude Fable 5.1 — legacy, demanding reasoning and long-horizon agentic work.</summary>
        public static ModelProfileTemplate ClaudeFable5_1 { get; } =
            Caching(CreateTemplate(Models.Anthropic.Fable51, FrontierModel | ModelCapability.ReasoningEffort, intelligenceTier: 5, maxContextTokens: 1_000_000, speedTier: 2, family: "claude"), read: 0.025m);

        /// <summary>Claude Haiku 5.5 — current-generation fast model, with adaptive thinking.</summary>
        public static ModelProfileTemplate ClaudeHaiku5_5 { get; } =
            Caching(CreateTemplate(Models.Anthropic.Haiku55, FrontierModel | ModelCapability.ReasoningEffort, intelligenceTier: 3, maxContextTokens: 1_000_000, speedTier: 5, family: "claude"), read: 0.1m);

        /// <summary>Claude Fable 5.2 — current generation, Anthropic's most capable widely released model.</summary>
        public static ModelProfileTemplate ClaudeFable5_2 { get; } =
            Caching(CreateTemplate(Models.Anthropic.Fable52, FrontierModel | ModelCapability.ReasoningEffort, intelligenceTier: 5, maxContextTokens: 1_000_000, speedTier: 2, family: "claude"), read: 0.025m);

        // Anthropic prices prompt-cache tokens against the input rate: a read at a fraction of it that differs by
        // model, a write at the default five-minute lifetime at 1.25 times it.
        private static ModelProfileTemplate Caching(ModelProfileTemplate template, decimal read) =>
            template with { CachedInputRateMultiplier = read, CacheWriteRateMultiplier = 1.25m };

#pragma warning restore ANNKE001
    }

    // ─────────────────────────────────────────────────────────────
    //  Google
    // ─────────────────────────────────────────────────────────────

    /// <summary>Google Gemini model templates.</summary>
    public static class Google
    {
        // This catalog must keep resolving deprecated model constants for its own Name
        // assignments below — ANNKE001 is expected and intentional here, not a call site to fix.
#pragma warning disable ANNKE001

        /// <summary>
        /// Gemini 3.1 Pro — flagship, frontier reasoning. Preview-only; the window is the one the
        /// API reports, which is half what this entry used to claim.
        /// </summary>
        public static ModelProfileTemplate Gemini3_1Pro { get; } =
            CreateTemplate(Models.Google.Gemini31Pro, FrontierModel | ModelCapability.AudioInput | ModelCapability.VideoInput | ModelCapability.ReasoningEffort, intelligenceTier: 5, maxContextTokens: 1_048_576, speedTier: 2, family: "gemini");

        // Gemini3_1Flash (gemini-3.1-flash) was removed — the API answers 404 for it. See
        // docs/reference/model-deprecations.md.

        // Gemini 2.5 takes a thinking budget, not the thinking level an effort is sent as: no ReasoningEffort.

        /// <summary>Gemini 2.5 Pro — frontier reasoning model with 1M context.</summary>
        public static ModelProfileTemplate Gemini2_5Pro { get; } =
            CreateTemplate(Models.Google.Gemini25Pro, FrontierModel | ModelCapability.AudioInput | ModelCapability.VideoInput, intelligenceTier: 5, maxContextTokens: 1_048_576, speedTier: 2, family: "gemini");

        /// <summary>Gemini 2.5 Flash — fast, cost-effective with thinking.</summary>
        public static ModelProfileTemplate Gemini2_5Flash { get; } =
            CreateTemplate(Models.Google.Gemini25Flash,
                FullModel | ModelCapability.Reasoning | ModelCapability.Vision | ModelCapability.AudioInput | ModelCapability.VideoInput,
                intelligenceTier: 3, maxContextTokens: 1_048_576, speedTier: 4, family: "gemini");

        // Gemini2_0Flash (gemini-2.0-flash, shutdown 2026-06-01) was removed — already past its
        // shutdown date. See docs/reference/model-deprecations.md.

        /// <summary>
        /// Gemini 3.7 Flash — current generation, 1M-token window as reported by the API.
        /// Capabilities and tiers carried forward from Gemini 3.6 Flash, which is the closest known
        /// baseline; nothing independent has confirmed them.
        /// </summary>
        public static ModelProfileTemplate Gemini3_7Flash { get; } =
            CreateTemplate(Models.Google.Gemini37Flash, FrontierModel | ModelCapability.AudioInput | ModelCapability.VideoInput | ModelCapability.ReasoningEffort, intelligenceTier: 5, maxContextTokens: 1_048_576, speedTier: 4, family: "gemini");

        /// <summary>Gemini 3.5 Flash — legacy, superseded by Gemini 3.6 Flash, still fully supported.</summary>
        public static ModelProfileTemplate Gemini3_5Flash { get; } =
            CreateTemplate(Models.Google.Gemini35Flash, FrontierModel | ModelCapability.AudioInput | ModelCapability.VideoInput | ModelCapability.ReasoningEffort, intelligenceTier: 5, maxContextTokens: 1_000_000, speedTier: 4, family: "gemini");

        /// <summary>Gemini 3.1 Flash-Lite — legacy, superseded by Gemini 3.5 Flash-Lite, still fully supported.</summary>
        public static ModelProfileTemplate Gemini3_1FlashLite { get; } =
            CreateTemplate(Models.Google.Gemini31FlashLite,
                FullModel | ModelCapability.Vision | ModelCapability.AudioInput | ModelCapability.VideoInput | ModelCapability.ReasoningEffort,
                intelligenceTier: 2, maxContextTokens: 1_000_000, speedTier: 5, family: "gemini");

        /// <summary>
        /// Gemini 3.6 Flash — current-gen, frontier-level agentic and coding performance. Context/speed
        /// carried forward from Gemini 3.5 Flash's spec — not independently confirmed beyond the
        /// models-page name listing.
        /// </summary>
        public static ModelProfileTemplate Gemini3_6Flash { get; } =
            CreateTemplate(Models.Google.Gemini36Flash, FrontierModel | ModelCapability.AudioInput | ModelCapability.VideoInput | ModelCapability.ReasoningEffort, intelligenceTier: 5, maxContextTokens: 1_000_000, speedTier: 4, family: "gemini");

        /// <summary>
        /// Gemini 3.5 Flash-Lite — current-gen, most cost-effective Gemini model, high-throughput.
        /// Context/speed carried forward from Gemini 3.1 Flash-Lite's spec — not independently
        /// confirmed beyond the models-page name listing.
        /// </summary>
        public static ModelProfileTemplate Gemini3_5FlashLite { get; } =
            CreateTemplate(Models.Google.Gemini35FlashLite,
                FullModel | ModelCapability.Vision | ModelCapability.AudioInput | ModelCapability.VideoInput | ModelCapability.ReasoningEffort,
                intelligenceTier: 2, maxContextTokens: 1_000_000, speedTier: 5, family: "gemini");

        // Gemini 3.8 Flash and the Gemini 4 line: windows as the API reports them. Capabilities and
        // tiers carried forward from Gemini 3.7 Flash, with Carbon and Argon slower as Google's
        // reasoning models; nothing independent has confirmed them.

        /// <summary>Gemini 3.8 Flash — 1,048,576-token window, 65,536-token output.</summary>
        public static ModelProfileTemplate Gemini3_8Flash { get; } =
            CreateTemplate(Models.Google.Gemini38Flash, FrontierModel | ModelCapability.AudioInput | ModelCapability.VideoInput | ModelCapability.ReasoningEffort, intelligenceTier: 5, maxContextTokens: 1_048_576, speedTier: 4, family: "gemini");

        /// <summary>Gemini 4 Carbon — strongest reasoning, 1,048,576-token window, 32,768-token output.</summary>
        public static ModelProfileTemplate Gemini4Carbon { get; } =
            CreateTemplate(Models.Google.Gemini4Carbon, FrontierModel | ModelCapability.AudioInput | ModelCapability.VideoInput | ModelCapability.ReasoningEffort, intelligenceTier: 5, maxContextTokens: 1_048_576, speedTier: 2, family: "gemini");

        /// <summary>Gemini 4 Argon — efficient frontier reasoning, 1,048,576-token window, 32,768-token output.</summary>
        public static ModelProfileTemplate Gemini4Argon { get; } =
            CreateTemplate(Models.Google.Gemini4Argon, FrontierModel | ModelCapability.AudioInput | ModelCapability.VideoInput | ModelCapability.ReasoningEffort, intelligenceTier: 5, maxContextTokens: 1_048_576, speedTier: 3, family: "gemini");

        /// <summary>Gemini 4 Hydrogen — the widely available Gemini 4 model, 1,048,576-token window, 65,536-token output.</summary>
        public static ModelProfileTemplate Gemini4Hydrogen { get; } =
            CreateTemplate(Models.Google.Gemini4Hydrogen, FrontierModel | ModelCapability.AudioInput | ModelCapability.VideoInput | ModelCapability.ReasoningEffort, intelligenceTier: 5, maxContextTokens: 1_048_576, speedTier: 4, family: "gemini");

#pragma warning restore ANNKE001

        /// <summary>
        /// Gemma 4 — Google's open-weight family, reachable both as a hosted Agent Platform id and
        /// by self-hosting the published weights.
        /// </summary>
        /// <remarks>
        /// <b>No per-size entries.</b> The identifier names the family, not a specific checkpoint, so
        /// <see cref="ModelClassification.SizeClass"/> is left unrecorded rather than guessed —
        /// a wrong size class would answer "can I run this?" incorrectly, which is the one question
        /// the facet exists for. Add sized entries when the deployed lineup is known.
        /// </remarks>
        public static ModelProfileTemplate Gemma4 { get; } = new()
        {
            Name = Models.Google.Gemma4,
            Capabilities = ChatModel,
            IntelligenceTier = 2,
            MaxContextTokens = 128_000,
            SpeedTier = 4,
            Classification = new ModelClassification
            {
                Weights = ModelWeights.OpenWeights,
                // The Gemma Terms of Use have no SPDX identifier and are not OSI-approved: they
                // carry use restrictions that an open-source licence would not.
                LicenseIsOsiApproved = false,
                Family = "gemma"
            }
        };
    }

    // ─────────────────────────────────────────────────────────────
    //  Meta (open-weight — self-hosted)
    // ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Meta Llama model templates for local / self-hosted inference
    /// (Ollama, llama.cpp, vLLM, TGI). Use <c>ToProfile(model)</c> for
    /// zero-cost, or <c>ToProfile(model, rates)</c> if running on a paid provider.
    /// </summary>
    public static class Meta
    {
        /// <summary>Llama 4 Scout — 17B active params, MoE, 10M context.</summary>
        public static ModelProfileTemplate Llama4Scout { get; } = new()
        {
            Name = "llama-4-scout",
            Capabilities = FullModel | ModelCapability.Vision,
            IntelligenceTier = 3,
            MaxContextTokens = 10_000_000,
            SpeedTier = 3,
            Classification = new ModelClassification
            {
                SizeClass = ModelSizeClass.Large,
                ApproxParametersB = 17,
                Weights = ModelWeights.OpenWeights,
                // No SPDX identifier exists for the Llama Community Licence, and it is not
                // OSI-approved: it carries acceptable-use restrictions and a monthly-active-user
                // threshold above which a separate grant is required.
                LicenseIsOsiApproved = false,
                Family = "llama"
            }
        };

        /// <summary>Llama 4 Maverick — 17B active params, MoE, 1M context.</summary>
        public static ModelProfileTemplate Llama4Maverick { get; } = new()
        {
            Name = "llama-4-maverick",
            Capabilities = FullModel | ModelCapability.Vision,
            IntelligenceTier = 4,
            MaxContextTokens = 1_048_576,
            SpeedTier = 2,
            Classification = new ModelClassification
            {
                SizeClass = ModelSizeClass.Large,
                ApproxParametersB = 17,
                Weights = ModelWeights.OpenWeights,
                // No SPDX identifier exists for the Llama Community Licence, and it is not
                // OSI-approved: it carries acceptable-use restrictions and a monthly-active-user
                // threshold above which a separate grant is required.
                LicenseIsOsiApproved = false,
                Family = "llama"
            }
        };

        /// <summary>Llama 3.3 70B — strong open-weight model.</summary>
        public static ModelProfileTemplate Llama3_3_70B { get; } = new()
        {
            Name = "llama-3.3-70b",
            Capabilities = ChatModel | ModelCapability.CodeGeneration,
            IntelligenceTier = 3,
            MaxContextTokens = 128_000,
            SpeedTier = 2,
            Classification = new ModelClassification
            {
                SizeClass = ModelSizeClass.Large,
                ApproxParametersB = 70,
                Weights = ModelWeights.OpenWeights,
                // No SPDX identifier exists for the Llama Community Licence, and it is not
                // OSI-approved: it carries acceptable-use restrictions and a monthly-active-user
                // threshold above which a separate grant is required.
                LicenseIsOsiApproved = false,
                Family = "llama"
            }
        };

        /// <summary>Llama 3.2 3B — compact, fast local model.</summary>
        public static ModelProfileTemplate Llama3_2_3B { get; } = new()
        {
            Name = "llama-3.2-3b",
            Capabilities = TextBase | ModelCapability.StructuredOutput,
            IntelligenceTier = 1,
            MaxContextTokens = 128_000,
            SpeedTier = 5,
            Classification = new ModelClassification
            {
                SizeClass = ModelSizeClass.Small,
                ApproxParametersB = 3,
                Weights = ModelWeights.OpenWeights,
                // No SPDX identifier exists for the Llama Community Licence, and it is not
                // OSI-approved: it carries acceptable-use restrictions and a monthly-active-user
                // threshold above which a separate grant is required.
                LicenseIsOsiApproved = false,
                Family = "llama"
            }
        };

        /// <summary>Llama 3.2 1B — ultra-light edge model.</summary>
        public static ModelProfileTemplate Llama3_2_1B { get; } = new()
        {
            Name = "llama-3.2-1b",
            Capabilities = TextBase,
            IntelligenceTier = 1,
            MaxContextTokens = 128_000,
            SpeedTier = 5,
            Classification = new ModelClassification
            {
                SizeClass = ModelSizeClass.Micro,
                ApproxParametersB = 1,
                Weights = ModelWeights.OpenWeights,
                // No SPDX identifier exists for the Llama Community Licence, and it is not
                // OSI-approved: it carries acceptable-use restrictions and a monthly-active-user
                // threshold above which a separate grant is required.
                LicenseIsOsiApproved = false,
                Family = "llama"
            }
        };
    }

    // ─────────────────────────────────────────────────────────────
    //  Mistral
    // ─────────────────────────────────────────────────────────────

    /// <summary>Mistral AI model templates.</summary>
    public static class Mistral
    {
        /// <summary>Mistral Large — flagship model.</summary>
        public static ModelProfileTemplate Large { get; } = new()
        {
            Name = "mistral-large-latest",
            Capabilities = FrontierModel,
            IntelligenceTier = 4,
            MaxContextTokens = 128_000,
            SpeedTier = 3,
            Classification = new ModelClassification
            {
                SizeClass = ModelSizeClass.Large,
                ApproxParametersB = 123,
                Weights = ModelWeights.ApiOnly,
                Family = "mistral"
            }
        };

        /// <summary>Mistral Small — cost-effective for most tasks.</summary>
        public static ModelProfileTemplate Small { get; } = new()
        {
            Name = "mistral-small-latest",
            Capabilities = ChatModel | ModelCapability.CodeGeneration | ModelCapability.Vision,
            IntelligenceTier = 2,
            MaxContextTokens = 128_000,
            SpeedTier = 4,
            Classification = new ModelClassification
            {
                SizeClass = ModelSizeClass.Medium,
                ApproxParametersB = 24,
                Weights = ModelWeights.OpenWeights,
                LicenseSpdx = "apache-2.0",
                LicenseIsOsiApproved = true,
                LicenseUri = new Uri("https://www.apache.org/licenses/LICENSE-2.0"),
                Family = "mistral"
            }
        };

        /// <summary>
        /// Ministral 3B — the small end of Mistral's line. Hosted-only: no weights are published for
        /// this size, which is why it is the one Ministral entry that cannot be self-hosted.
        /// </summary>
        public static ModelProfileTemplate Ministral3B { get; } = new()
        {
            Name = "ministral-3b",
            Capabilities = ChatModel,
            IntelligenceTier = 1,
            MaxContextTokens = 128_000,
            SpeedTier = 5,
            Classification = new ModelClassification
            {
                SizeClass = ModelSizeClass.Small,
                ApproxParametersB = 3,
                Weights = ModelWeights.ApiOnly,
                Family = "ministral"
            }
        };

        /// <summary>
        /// Ministral 8B — weights are published, but under a research licence rather than an
        /// OSI-approved one. Recorded as obtainable-but-restricted, which is exactly the distinction
        /// a licence policy needs to see.
        /// </summary>
        public static ModelProfileTemplate Ministral8B { get; } = new()
        {
            Name = "ministral-8b",
            Capabilities = ChatModel | ModelCapability.CodeGeneration,
            IntelligenceTier = 2,
            MaxContextTokens = 128_000,
            SpeedTier = 4,
            Classification = new ModelClassification
            {
                SizeClass = ModelSizeClass.Small,
                ApproxParametersB = 8,
                Weights = ModelWeights.OpenWeights,
                LicenseIsOsiApproved = false,
                Family = "ministral"
            }
        };

        /// <summary>Mistral Nemo — 12B open-weight, fast local inference.</summary>
        public static ModelProfileTemplate Nemo { get; } = new()
        {
            Name = "mistral-nemo",
            Capabilities = ChatModel | ModelCapability.CodeGeneration,
            IntelligenceTier = 2,
            MaxContextTokens = 128_000,
            SpeedTier = 4,
            Classification = new ModelClassification
            {
                SizeClass = ModelSizeClass.Medium,
                ApproxParametersB = 12,
                Weights = ModelWeights.OpenWeights,
                LicenseSpdx = "apache-2.0",
                LicenseIsOsiApproved = true,
                LicenseUri = new Uri("https://www.apache.org/licenses/LICENSE-2.0"),
                Family = "mistral"
            }
        };
    }

    // ─────────────────────────────────────────────────────────────
    //  DeepSeek
    // ─────────────────────────────────────────────────────────────

    /// <summary>DeepSeek model templates.</summary>
    public static class DeepSeek
    {
        /// <summary>DeepSeek V3 — MoE general-purpose model.</summary>
        public static ModelProfileTemplate V3 { get; } = new()
        {
            Name = "deepseek-chat",
            Capabilities = FullModel,
            IntelligenceTier = 3,
            MaxContextTokens = 128_000,
            SpeedTier = 3,
            Classification = new ModelClassification
            {
                SizeClass = ModelSizeClass.Large,
                ApproxParametersB = 37,
                Weights = ModelWeights.OpenWeights,
                LicenseIsOsiApproved = false,
                Family = "deepseek"
            }
        };

        /// <summary>DeepSeek R1 — reasoning-focused model.</summary>
        public static ModelProfileTemplate R1 { get; } = new()
        {
            Name = "deepseek-reasoner",
            Capabilities = FullModel | ModelCapability.Reasoning,
            IntelligenceTier = 4,
            MaxContextTokens = 128_000,
            SpeedTier = 2,
            Classification = new ModelClassification
            {
                SizeClass = ModelSizeClass.Large,
                ApproxParametersB = 37,
                Weights = ModelWeights.OpenWeights,
                LicenseSpdx = "mit",
                LicenseIsOsiApproved = true,
                LicenseUri = new Uri("https://opensource.org/license/mit"),
                Family = "deepseek"
            }
        };
    }

    // ─────────────────────────────────────────────────────────────
    //  Microsoft (open-weight — self-hosted)
    // ─────────────────────────────────────────────────────────────

    /// <summary>Microsoft Phi model templates. Open weights under an OSI-approved licence.</summary>
    public static class Microsoft
    {
        /// <summary>Phi-4 Mini — ~3.8B, the small end of the family and a workstation-class model.</summary>
        public static ModelProfileTemplate Phi4Mini { get; } = new()
        {
            Name = "phi-4-mini",
            Capabilities = ChatModel,
            IntelligenceTier = 1,
            MaxContextTokens = 128_000,
            SpeedTier = 5,
            Classification = PhiWeights(ModelSizeClass.Small, approxParametersB: 3.8)
        };

        /// <summary>Phi-4 — ~14B, strong reasoning for its size.</summary>
        public static ModelProfileTemplate Phi4 { get; } = new()
        {
            Name = "phi-4",
            Capabilities = ChatModel | ModelCapability.CodeGeneration | ModelCapability.Reasoning,
            IntelligenceTier = 2,
            MaxContextTokens = 16_000,
            SpeedTier = 4,
            Classification = PhiWeights(ModelSizeClass.Medium, approxParametersB: 14)
        };

        private static ModelClassification PhiWeights(ModelSizeClass sizeClass, double approxParametersB) => new()
        {
            SizeClass = sizeClass,
            ApproxParametersB = approxParametersB,
            Weights = ModelWeights.OpenWeights,
            LicenseSpdx = "mit",
            LicenseIsOsiApproved = true,
            LicenseUri = new Uri("https://opensource.org/license/mit"),
            Family = "phi"
        };
    }

    // ─────────────────────────────────────────────────────────────
    //  Alibaba (open-weight — self-hosted)
    // ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Alibaba Qwen model templates. The widest spread at the small end of any family here, and
    /// Apache-2.0 across the sizes below.
    /// </summary>
    public static class Alibaba
    {
        /// <summary>Qwen 3 0.6B — the smallest entry in the catalogue. CPU-viable.</summary>
        public static ModelProfileTemplate Qwen3_0_6B { get; } = new()
        {
            Name = "qwen3-0.6b",
            Capabilities = TextBase,
            IntelligenceTier = 1,
            MaxContextTokens = 32_000,
            SpeedTier = 5,
            Classification = QwenWeights(ModelSizeClass.Micro, approxParametersB: 0.6)
        };

        /// <summary>Qwen 3 4B — small enough for a laptop, capable enough for tool use.</summary>
        public static ModelProfileTemplate Qwen3_4B { get; } = new()
        {
            Name = "qwen3-4b",
            Capabilities = ChatModel,
            IntelligenceTier = 1,
            MaxContextTokens = 32_000,
            SpeedTier = 5,
            Classification = QwenWeights(ModelSizeClass.Small, approxParametersB: 4)
        };

        /// <summary>Qwen 3 8B — the upper end of the single-consumer-GPU tier.</summary>
        public static ModelProfileTemplate Qwen3_8B { get; } = new()
        {
            Name = "qwen3-8b",
            Capabilities = ChatModel | ModelCapability.CodeGeneration,
            IntelligenceTier = 2,
            MaxContextTokens = 32_000,
            SpeedTier = 4,
            Classification = QwenWeights(ModelSizeClass.Small, approxParametersB: 8)
        };

        private static ModelClassification QwenWeights(ModelSizeClass sizeClass, double approxParametersB) => new()
        {
            SizeClass = sizeClass,
            ApproxParametersB = approxParametersB,
            Weights = ModelWeights.OpenWeights,
            LicenseSpdx = "apache-2.0",
            LicenseIsOsiApproved = true,
            LicenseUri = new Uri("https://www.apache.org/licenses/LICENSE-2.0"),
            Family = "qwen"
        };
    }
}
