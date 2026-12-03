// src/SqlFerret.Core/Ingestion/PushStream.cs
using System.Collections.Concurrent;

namespace SqlFerret.Core.Ingestion;

/// <summary>
/// Fait d'une source qui pousse ses éléments par rappel (XELite) une séquence tirée, à travers
/// une file bornée. Le producteur tourne sur une tâche à part et s'arrête quand la file est
/// pleine : la mémoire tenue ne dépend plus de la taille du fichier, et la lecture avance
/// pendant que le consommateur traite.
/// <para>Un consommateur qui s'arrête avant la fin annule le producteur. Une erreur du
/// producteur remonte au consommateur une fois les éléments déjà poussés rendus.</para>
/// </summary>
public static class PushStream
{
    public static IEnumerable<T> Enumerate<T>(
        Func<Func<T, Task>, CancellationToken, Task> produce, int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);

        using var queue = new BlockingCollection<T>(capacity);
        using var cts = new CancellationTokenSource();
        var token = cts.Token;

        var producer = Task.Run(async () =>
        {
            try
            {
                await produce(item =>
                {
                    queue.Add(item, token);
                    return Task.CompletedTask;
                }, token);
            }
            finally { queue.CompleteAdding(); }
        });

        try
        {
            foreach (var item in queue.GetConsumingEnumerable())
                yield return item;
            producer.GetAwaiter().GetResult();   // relance l'erreur du producteur, déballée
        }
        finally
        {
            if (!producer.IsCompleted)
            {
                cts.Cancel();
                try { producer.Wait(); }
                catch (AggregateException) { /* arrêt demandé par le consommateur */ }
            }
        }
    }
}
