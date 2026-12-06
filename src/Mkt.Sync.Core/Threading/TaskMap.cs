namespace Mkt.Sync.Core.Threading;

/// <summary>
/// Fan-out limitado que devolve os resultados na ordem da entrada.
///
/// A ordem é o que garante que o <c>Dedupe</c> de cada plataforma continue
/// escolhendo as mesmas linhas depois que as páginas passam a ser buscadas em
/// paralelo. É propriedade testada, não efeito colateral.
///
/// Morava dentro de <c>VtexOrderFetcher</c> e alocava uma <see cref="Task"/> por
/// item adiantado — 3.000 tasks paradas no semáforo para um dia das Lojas Torra.
/// </summary>
public static class TaskMap
{
    public static async Task<TResult[]> All<T, TResult>(
        IReadOnlyList<T> items,
        int limit,
        Func<T, int, Task<TResult>> work,
        CancellationToken cancellationToken)
    {
        var results = new TResult[items.Count];
        if (items.Count == 0)
            return results;

        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Max(1, limit),
            CancellationToken = cancellationToken,
        };

        await Parallel.ForEachAsync(
            Enumerable.Range(0, items.Count),
            options,
            async (index, _) => results[index] = await work(items[index], index));

        return results;
    }
}
