using System.Diagnostics.CodeAnalysis;
using System.Runtime.ExceptionServices;

namespace Ananke.Orchestration.Knowledge.Documents;

/// <summary>
/// Several records steps given to <see cref="DocumentProcessor.Records"/> as one: one
/// <c>DatedRecordExtractor&lt;TRecord&gt;</c> per record type, say, each with its own model call, sharing a store when
/// each names its own <c>RecordType</c>. Each step is run on the document in turn. A step that throws doesn't stop the
/// ones after it: once every step has run, its exception is thrown, or an <see cref="AggregateException"/> holding each
/// when more than one threw.
/// </summary>
/// <remarks>
/// Steps whose <see cref="IDocumentRecords.Owns"/> would delete each other's records are refused: where they reach the
/// same records of one store, a step that replaces every extracted record beside any other step that replaces records,
/// or two steps that replace the same record type. A store reached through <see cref="Linking.LinkedKnowledgeStore"/>,
/// <see cref="Catalog.CatalogAwareKnowledgeStore"/> or an <see cref="IKnowledgeStoreDecorator"/> counts as the store
/// they decorate, and two steps there reach the same records unless their decorators' scopes give one key different
/// values: steps on stores scoped to different entities are not refused, a scoped step beside an unscoped one is. Past
/// those, stores are told apart by reference, so two store instances over one table or collection (two registrations,
/// a transient one from DI, a decorator of your own) are not told apart, and the steps on them are not refused.
/// </remarks>
[Experimental(ExperimentalApis.KnowledgeBase, Message = ExperimentalApis.KnowledgeBaseMessage, UrlFormat = ExperimentalApis.UrlFormat)]
public sealed class CompositeDocumentRecords : IDocumentRecords
{
    private readonly IDocumentRecords[] _steps;

    /// <summary>Runs <paramref name="steps"/> in order.</summary>
    /// <exception cref="ArgumentException">
    /// A step is null, or two steps would delete each other's records (see <see cref="IDocumentRecords.Owns"/>).
    /// </exception>
    public CompositeDocumentRecords(params IDocumentRecords[] steps)
    {
        ArgumentNullException.ThrowIfNull(steps);
        if (steps.Any(step => step is null))
            throw new ArgumentException("A records step is null.", nameof(steps));
        _steps = [.. steps];
        Owns = [.. _steps.SelectMany(step => step.Owns)];
        WritesTo = [.. _steps.SelectMany(step => step.WritesTo)];

        var owned = Owns.Select(r => (Reached: Decorated(r.Store), r.RecordType)).ToList();
        for (var i = 0; i < owned.Count; i++)
        {
            for (var j = i + 1; j < owned.Count; j++)
            {
                var (a, b) = (owned[i], owned[j]);
                if (!SameRecords(a.Reached, b.Reached))
                    continue;
                var name = Describe(a.Reached, b.Reached);
                if (a.RecordType is null || b.RecordType is null)
                    throw new ArgumentException(
                        $"A records step with no RecordType replaces every extracted record in its store ({name}), "
                        + "so it can't share that store with another extractor: give each its own RecordType.", nameof(steps));
                if (string.Equals(a.RecordType, b.RecordType, StringComparison.Ordinal))
                    throw new ArgumentException(
                        $"Two records steps replace the record type '{a.RecordType}' in one store ({name}): "
                        + "give each its own RecordType.", nameof(steps));
            }
        }
    }

    /// <summary>
    /// The store <paramref name="store"/> decorates, through any linked or catalog-aware store or
    /// <see cref="IKnowledgeStoreDecorator"/>, with the scope its decorators give it (the one nearer the store winning
    /// for a key both set).
    /// </summary>
    internal static (IKnowledgeStore Store, IReadOnlyDictionary<string, string> Scope) Decorated(IKnowledgeStore store)
    {
        var scope = new Dictionary<string, string>(StringComparer.Ordinal);
        while (true)
        {
            switch (store)
            {
                case Linking.LinkedKnowledgeStore linked:
                    store = linked.Inner;
                    break;
                case Catalog.CatalogAwareKnowledgeStore catalogAware:
                    store = catalogAware.Inner;
                    break;
                case IKnowledgeStoreDecorator decorator:
                    foreach (var (key, value) in decorator.Scope)
                        scope[key] = value;
                    store = decorator.Inner;
                    break;
                default:
                    return (store, scope);
            }
        }
    }

    /// <summary>Whether two <see cref="Decorated"/> stores reach the same records: one store, and no key given different values.</summary>
    internal static bool SameRecords(
        (IKnowledgeStore Store, IReadOnlyDictionary<string, string> Scope) a,
        (IKnowledgeStore Store, IReadOnlyDictionary<string, string> Scope) b) =>
        ReferenceEquals(a.Store, b.Store)
        && !a.Scope.Any(entry => b.Scope.TryGetValue(entry.Key, out var other) && !string.Equals(entry.Value, other, StringComparison.Ordinal));

    /// <summary>The store's type, and each side's scope when either has one.</summary>
    internal static string Describe(
        (IKnowledgeStore Store, IReadOnlyDictionary<string, string> Scope) a,
        (IKnowledgeStore Store, IReadOnlyDictionary<string, string> Scope) b)
    {
        static string Scope(IReadOnlyDictionary<string, string> scope) => scope.Count == 0
            ? "unscoped"
            : "scoped to " + string.Join(", ", scope.OrderBy(e => e.Key, StringComparer.Ordinal).Select(e => $"{e.Key} = '{e.Value}'"));
        var name = a.Store.GetType().Name;
        return a.Scope.Count == 0 && b.Scope.Count == 0 ? name : $"{name}, {Scope(a.Scope)} and {Scope(b.Scope)}";
    }

    /// <inheritdoc />
    /// <remarks>What each of the steps replaces.</remarks>
    public IReadOnlyList<(IKnowledgeStore Store, string? RecordType)> Owns { get; }

    /// <inheritdoc />
    /// <remarks>What each of the steps writes to.</remarks>
    public IReadOnlyList<IKnowledgeStore> WritesTo { get; }

    /// <inheritdoc />
    /// <returns>How many records the steps stored, and refused, together.</returns>
    public async Task<(int Stored, int Refused)> ExtractAsync(
        string sourceId, ExtractedDocument document, IReadOnlyDictionary<string, string> header, CancellationToken ct = default)
    {
        var (stored, refused) = (0, 0);
        List<Exception> failures = [];
        foreach (var step in _steps)
        {
            try
            {
                var result = await step.ExtractAsync(sourceId, document, header, ct).ConfigureAwait(false);
                stored += result.Stored;
                refused += result.Refused;
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                failures.Add(e);
            }
        }

        if (failures.Count == 1)
            ExceptionDispatchInfo.Throw(failures[0]);
        if (failures.Count > 1)
            throw new AggregateException($"{failures.Count} records steps failed for '{sourceId}'.", failures);
        return (stored, refused);
    }
}
