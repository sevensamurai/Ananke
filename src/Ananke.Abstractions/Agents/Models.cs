namespace Ananke.Abstractions.Agents;

/// <summary>
/// Known model identifiers for each provider. These are the <b>shortest strings
/// the provider SDK actually accepts</b> — no date suffixes, no aliases.
/// </summary>
/// <remarks>
/// <para>
/// Use these constants in manifests (<c>model:</c> field), model mappers,
/// and anywhere a model identifier is needed. The provider SDK resolves
/// each to the latest point release automatically.
/// </para>
/// <para>
/// Pinned, date-suffixed versions of a model (e.g. <c>{model}-YYYYMMDD</c>) still work as
/// passthrough — these constants represent the <b>recommended default</b>, not the only valid
/// string. A pin only stays valid as long as the provider keeps serving that exact snapshot; see
/// <see href="https://github.com/sevensamurai/Ananke/blob/main/docs/reference/model-deprecations.md"/>
/// before relying on one long-term.
/// </para>
/// <para>
/// Constants marked <see cref="ObsoleteAttribute"/> are <b>Deprecated</b> — still callable, but
/// superseded. See <see href="https://github.com/sevensamurai/Ananke/blob/main/docs/reference/model-deprecations.md"/>
/// for the full lifecycle table and policy.
/// </para>
/// <para>
/// <b>Each provider class carries a <c>Starred</c> constant</b> — the model Ananke suggests when
/// the caller has expressed no preference (the general-purpose pick, not the flagship and not the
/// cheapest). Prefer it over naming an id directly. It is deliberately a <see langword="const"/>
/// aliasing another <see langword="const"/> in the same class, so the day a starred model is marked
/// <see cref="ObsoleteAttribute"/> the alias stops compiling and a stale star becomes a <b>build
/// error</b> — stronger than a runtime catalog lookup, which returns a string no analyzer can
/// inspect. A star moved to a <b>Legacy</b> model does not break the build (Legacy carries no
/// <see cref="ObsoleteAttribute"/>); <c>StarredModelTests</c> covers that gap. The choice cannot be
/// derived from <c>ModelCatalog</c>'s tiers — <c>claude-opus-5-5</c> and <c>claude-fable-5-2</c> are
/// identical on both intelligence and speed — so it is recorded here on purpose.
/// </para>
/// <para>
/// Every public <see langword="const"/> string in a provider class is a model id (or the
/// <c>Starred</c> alias of one): the design-time <c>ModelCatalog</c> reads them all as its known
/// models.
/// </para>
/// </remarks>
public static class Models
{
    // Every constant in this file necessarily assigns its own literal id as its value — for a
    // Deprecated constant, that literal always matches model-lifecycle.json by construction.
    // ANNKE002 exists to catch a deprecated literal showing up somewhere else in the codebase
    // (a mapper table, a manifest example, a hardcoded default), not the one place a deprecated
    // id is *expected* to appear: right here, as the constant's own value.
#pragma warning disable ANNKE002

    private const string DeprecationDocs =
        "https://github.com/sevensamurai/Ananke/blob/main/docs/reference/model-deprecations.md#{0}";


    /// <summary>OpenAI model identifiers. Already short — these are the wire names.</summary>
    public static class OpenAI
    {
        // Retired models are removed outright, as for Anthropic. Their ids, dates and replacements:
        // docs/reference/model-deprecations.md, "Removed models".

        /// <summary>GPT-4.1 — flagship reasoning model.</summary>
        [Obsolete("gpt-4.1 is deprecated; use Models.OpenAI.Gpt56Sol.",
            DiagnosticId = "ANNKE001", UrlFormat = DeprecationDocs)]
        public const string Gpt41 = "gpt-4.1";

        /// <summary>GPT-4.1 Mini — fast, cost-efficient.</summary>
        [Obsolete("gpt-4.1-mini is deprecated; use Models.OpenAI.Gpt56Terra.",
            DiagnosticId = "ANNKE001", UrlFormat = DeprecationDocs)]
        public const string Gpt41Mini = "gpt-4.1-mini";

        /// <summary>GPT-4o — multimodal flagship (prior generation).</summary>
        [Obsolete("gpt-4o is deprecated; use Models.OpenAI.Gpt56Sol.",
            DiagnosticId = "ANNKE001", UrlFormat = DeprecationDocs)]
        public const string Gpt4o = "gpt-4o";

        /// <summary>GPT-4o Mini — fast multimodal (prior generation).</summary>
        [Obsolete("gpt-4o-mini is deprecated; use Models.OpenAI.Gpt56Terra.",
            DiagnosticId = "ANNKE001", UrlFormat = DeprecationDocs)]
        public const string Gpt4oMini = "gpt-4o-mini";

        /// <summary>o3 — reasoning model.</summary>
        [Obsolete("o3 is deprecated; use Models.OpenAI.Gpt56Sol.",
            DiagnosticId = "ANNKE001", UrlFormat = DeprecationDocs)]
        public const string O3 = "o3";

        /// <summary>GPT-5 — prior generation, reasoning and coding.</summary>
        [Obsolete("gpt-5 is deprecated; use Models.OpenAI.Gpt56Sol.",
            DiagnosticId = "ANNKE001", UrlFormat = DeprecationDocs)]
        public const string Gpt5 = "gpt-5";

        /// <summary>GPT-5 Mini — prior generation, fast and cost-efficient.</summary>
        [Obsolete("gpt-5-mini is deprecated; use Models.OpenAI.Gpt56Terra.",
            DiagnosticId = "ANNKE001", UrlFormat = DeprecationDocs)]
        public const string Gpt5Mini = "gpt-5-mini";

        /// <summary>GPT-5 Nano — prior generation, smallest and cheapest.</summary>
        [Obsolete("gpt-5-nano is deprecated; use Models.OpenAI.Gpt56Luna.",
            DiagnosticId = "ANNKE001", UrlFormat = DeprecationDocs)]
        public const string Gpt5Nano = "gpt-5-nano";

        /// <summary>GPT-5.2 — legacy incremental update, two generations behind current.</summary>
        [Obsolete("gpt-5.2 is deprecated; use Models.OpenAI.Gpt56Sol.",
            DiagnosticId = "ANNKE001", UrlFormat = DeprecationDocs)]
        public const string Gpt52 = "gpt-5.2";

        /// <summary>GPT-5.4 — legacy, 1M-class context, still fully supported.</summary>
        public const string Gpt54 = "gpt-5.4";

        /// <summary>GPT-5.4 Mini — legacy, fast distillation of GPT-5.4.</summary>
        public const string Gpt54Mini = "gpt-5.4-mini";

        /// <summary>GPT-5.4 Nano — fastest and cheapest of the 5.4 line; shuts down 2027-04-01.</summary>
        [Obsolete("gpt-5.4-nano is deprecated; use Models.OpenAI.Gpt6Luna.",
            DiagnosticId = "ANNKE001", UrlFormat = DeprecationDocs)]
        public const string Gpt54Nano = "gpt-5.4-nano";

        /// <summary>GPT-5.5 — legacy flagship, complex reasoning and coding.</summary>
        public const string Gpt55 = "gpt-5.5";

        /// <summary>GPT-5.6 Sol — current generation flagship: frontier reasoning across coding, research, and agentic/computer-use work.</summary>
        public const string Gpt56Sol = "gpt-5.6-sol";

        /// <summary>GPT-5.6 Terra — current generation, balances capability and cost for everyday tasks.</summary>
        public const string Gpt56Terra = "gpt-5.6-terra";

        /// <summary>GPT-5.6 Luna — current generation, fastest and lowest-cost of the 5.6 line.</summary>
        public const string Gpt56Luna = "gpt-5.6-luna";

        // The GPT-6 line below: each id is in OpenAI's list-models answer and answered a live call
        // (through OpenRouter, openai/<id>) on 2026-11-18. The -pro and :batch variants are not listed.

        /// <summary>GPT-6 Sol — first GPT-6 release, frontier reasoning, 1.05M context, 128K output.</summary>
        /// <remarks>Served and answering a live call on 2026-11-18; not on OpenAI's models page, which lists GPT-6.2 Sol.</remarks>
        public const string Gpt6Sol = "gpt-6-sol";

        /// <summary>GPT-6 Luna — fastest and lowest-cost of the GPT-6 line, 1.05M context, 128K output.</summary>
        /// <remarks>Served and answering a live call on 2026-11-18.</remarks>
        public const string Gpt6Luna = "gpt-6-luna";

        /// <summary>GPT-6 Astra — flagship of the first GPT-6 release, 1.05M context, 128K output.</summary>
        /// <remarks>Served and answering a live call on 2026-11-18; not on OpenAI's models page, which lists GPT-6.2 Astra.</remarks>
        public const string Gpt6Astra = "gpt-6-astra";

        /// <summary>GPT-6.1 Sol — frontier reasoning, 1.05M context, 128K output.</summary>
        /// <remarks>Served and answering a live call on 2026-11-18; not on OpenAI's models page, which lists GPT-6.2 Sol.</remarks>
        public const string Gpt61Sol = "gpt-6.1-sol";

        /// <summary>GPT-6.1 Terra — balances capability and cost for everyday tasks, 1.05M context, 128K output.</summary>
        /// <remarks>Served and answering a live call on 2026-11-18.</remarks>
        public const string Gpt61Terra = "gpt-6.1-terra";

        /// <summary>GPT-6.2 Sol — balances intelligence and cost at the frontier, 1.05M context, 128K output.</summary>
        /// <remarks>Served and answering a live call on 2026-11-18.</remarks>
        public const string Gpt62Sol = "gpt-6.2-sol";

        /// <summary>GPT-6.2 Astra — OpenAI's flagship, 1.05M context, 128K output.</summary>
        /// <remarks>Served and answering a live call on 2026-11-18.</remarks>
        public const string Gpt62Astra = "gpt-6.2-astra";

        /// <summary>The OpenAI model Ananke suggests by default — see the <see cref="Models"/> remarks.</summary>
        public const string Starred = Gpt56Luna;
    }

    /// <summary>
    /// Anthropic Claude model identifiers. The SDK accepts these without
    /// the date suffix (e.g. <c>claude-sonnet-4</c> resolves to the latest
    /// point release of Sonnet 4).
    /// </summary>
    public static class Anthropic
    {
        // Retired models are removed outright rather than kept as Retired-status constants: a
        // constant for a model the provider no longer serves only lets new code reference an
        // always-failing id. Removed so far: Opus4, Sonnet4, Sonnet35, Haiku35, Opus41.
        // Retirement dates and replacements: docs/reference/model-deprecations.md.

        /// <summary>Claude Opus 4.8 — legacy, most capable of its generation, still fully supported.</summary>
        public const string Opus48 = "claude-opus-4-8";

        /// <summary>Claude Sonnet 4.6 — legacy, balanced performance and speed, still fully supported.</summary>
        public const string Sonnet46 = "claude-sonnet-4-6";

        /// <summary>Claude Haiku 4.5 — legacy, fast and compact, still fully supported.</summary>
        public const string Haiku45 = "claude-haiku-4-5";

        /// <summary>Claude Sonnet 5 — legacy, balanced performance and speed, still fully supported.</summary>
        public const string Sonnet5 = "claude-sonnet-5";

        /// <summary>Claude Opus 5 — legacy, complex agentic coding and enterprise work, still fully supported.</summary>
        public const string Opus5 = "claude-opus-5";

        /// <summary>Claude Fable 5 — legacy Mythos-class frontier model, complex reasoning, still fully supported.</summary>
        public const string Fable5 = "claude-fable-5";

        /// <summary>Claude Sonnet 5.5 — current generation, the best combination of speed and intelligence.</summary>
        public const string Sonnet55 = "claude-sonnet-5-5";

        /// <summary>Claude Opus 5.5 — current generation, long-running agentic coding and knowledge work.</summary>
        public const string Opus55 = "claude-opus-5-5";

        /// <summary>Claude Fable 5.1 — legacy, demanding reasoning and long-horizon agentic work, still fully supported.</summary>
        public const string Fable51 = "claude-fable-5-1";

        /// <summary>Claude Haiku 5.5 — current generation, fastest, for high-volume and latency-sensitive work.</summary>
        public const string Haiku55 = "claude-haiku-5-5";

        /// <summary>Claude Fable 5.2 — current generation, Anthropic's most capable widely released model.</summary>
        public const string Fable52 = "claude-fable-5-2";

        /// <summary>The Anthropic model Ananke suggests by default — see the <see cref="Models"/> remarks.</summary>
        public const string Starred = Sonnet55;
    }

    /// <summary>Google Gemini model identifiers. Already short wire names.</summary>
    public static class Google
    {
        /// <summary>
        /// Gemini 3.1 Pro — flagship, frontier reasoning. <b>Preview-only: the wire id carries the
        /// suffix</b>, and the unsuffixed <c>gemini-3.1-pro</c> answers 404.
        /// </summary>
        /// <remarks>
        /// Verified against <c>ListModels</c> and a live call on 2026-08-30 — the pro line has no GA
        /// id yet, while the flash line does. Named here as the id that works rather than the one
        /// the naming scheme implies: a constant whose value 404s is worse than a suffix.
        /// </remarks>
        public const string Gemini31Pro = "gemini-3.1-pro-preview";

        // Gemini31Flash (gemini-3.1-flash) was removed — the API answers 404 for it, so it is
        // retired rather than legacy. Its consumers moved to Gemini36Flash. See
        // docs/reference/model-deprecations.md.

        /// <summary>Gemini 3.1 Flash Image — multimodal variant with image generation.</summary>
        public const string Gemini31FlashImage = "gemini-3.1-flash-image";

        /// <summary>Gemini 3.1 Flash-Lite — legacy, superseded by Gemini 3.5 Flash-Lite, still fully supported.</summary>
        public const string Gemini31FlashLite = "gemini-3.1-flash-lite";

        /// <summary>Gemini 3.5 Flash — legacy, superseded by Gemini 3.6 Flash, still fully supported.</summary>
        public const string Gemini35Flash = "gemini-3.5-flash";

        /// <summary>
        /// Gemini 3.5 Flash-Lite — current generation, most cost-effective Gemini model, high-throughput.
        /// Context window/latency not independently confirmed beyond the models-page listing; carried
        /// forward from Gemini 3.1 Flash-Lite's spec as the closest known baseline.
        /// </summary>
        public const string Gemini35FlashLite = "gemini-3.5-flash-lite";

        /// <summary>
        /// Gemini 3.6 Flash — current generation, frontier-level agentic and coding performance.
        /// Context window/latency not independently confirmed beyond the models-page listing; carried
        /// forward from Gemini 3.5 Flash's spec as the closest known baseline.
        /// </summary>
        public const string Gemini36Flash = "gemini-3.6-flash";

        /// <summary>
        /// Gemini 3.7 Flash — current generation, 1M-token window. Whether it supersedes
        /// <see cref="Gemini36Flash"/> is not recorded: both are served, and the provider has not
        /// said. The starred model is unchanged until something says otherwise.
        /// </summary>
        public const string Gemini37Flash = "gemini-3.7-flash";

        /// <summary>
        /// Gemini 3.8 Flash — current generation, 1,048,576-token window, 65,536-token output.
        /// Whether it supersedes <see cref="Gemini37Flash"/> or <see cref="Gemini36Flash"/> is not
        /// recorded: all three are served.
        /// </summary>
        /// <remarks>In Google's list-models answer and answering a live call (through OpenRouter) on 2026-11-18.</remarks>
        public const string Gemini38Flash = "gemini-3.8-flash";

        /// <summary>Gemini 4 Carbon — Google's strongest reasoning model, 1,048,576-token window, 32,768-token output.</summary>
        /// <remarks>In Google's list-models answer and answering a live call (through OpenRouter) on 2026-11-18.</remarks>
        public const string Gemini4Carbon = "gemini-4-carbon";

        /// <summary>Gemini 4 Argon — efficient Gemini 4 frontier reasoning, 1,048,576-token window, 32,768-token output.</summary>
        /// <remarks>In Google's list-models answer and answering a live call (through OpenRouter) on 2026-11-18.</remarks>
        public const string Gemini4Argon = "gemini-4-argon";

        /// <summary>Gemini 4 Hydrogen — the widely available Gemini 4 model, 1,048,576-token window, 65,536-token output.</summary>
        /// <remarks>In Google's list-models answer and answering a live call (through OpenRouter) on 2026-11-18.</remarks>
        public const string Gemini4Hydrogen = "gemini-4-hydrogen";

        /// <summary>Gemma 4 — open-weight model available via Agent Platform / Model Garden.</summary>
        public const string Gemma4 = "gemma-4";

        /// <summary>Lyria 3 — Google DeepMind music / audio generation model.</summary>
        public const string Lyria3 = "lyria-3";

        /// <summary>Gemini 2.5 Pro — flagship, complex tasks. From 2026-12-01 the API routes it to gemini-3.8-flash.</summary>
        [Obsolete("gemini-2.5-pro is deprecated; use Models.Google.Gemini38Flash.",
            DiagnosticId = "ANNKE001", UrlFormat = DeprecationDocs)]
        public const string Gemini25Pro = "gemini-2.5-pro";

        /// <summary>Gemini 2.5 Flash — fast, balanced. From 2026-12-01 the API routes it to gemini-3.5-flash-lite.</summary>
        [Obsolete("gemini-2.5-flash is deprecated; use Models.Google.Gemini35FlashLite.",
            DiagnosticId = "ANNKE001", UrlFormat = DeprecationDocs)]
        public const string Gemini25Flash = "gemini-2.5-flash";

        // Gemini20Flash and Gemini20FlashLite (gemini-2.0-flash / -lite, shutdown 2026-06-01) were
        // removed — already past their shutdown date. See docs/reference/model-deprecations.md.

        /// <summary>The Google model Ananke suggests by default — see the <see cref="Models"/> remarks.</summary>
        public const string Starred = Gemini36Flash;
    }

#pragma warning restore ANNKE002
}
