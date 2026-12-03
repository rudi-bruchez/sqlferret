// tests/SqlFerret.Core.Tests/PushStreamTests.cs
using SqlFerret.Core.Ingestion;
using Xunit;

/// <summary>
/// XELite pousse ses événements par rappel. XelReader les rangeait tous dans une liste avant
/// d'en rendre un seul : 760 000 événements, plus de 4 Go, et une lecture qui ne recouvrait jamais
/// le traitement. PushStream fait de la poussée une séquence tirée, à travers une file bornée.
/// </summary>
public class PushStreamTests
{
    [Fact]
    public void Yields_every_pushed_item_in_order()
    {
        var items = PushStream.Enumerate<int>(async (push, ct) =>
        {
            for (int i = 0; i < 10_000; i++) await push(i);
        }, capacity: 64);

        Assert.Equal(Enumerable.Range(0, 10_000), items);
    }

    [Fact]
    public void The_producer_never_runs_more_than_the_capacity_ahead()
    {
        const int capacity = 50;
        long produced = 0, maxAhead = 0;

        long consumed = 0;
        foreach (var _ in PushStream.Enumerate<int>(async (push, ct) =>
                 {
                     for (int i = 0; i < 5_000; i++)
                     {
                         await push(i);
                         Interlocked.Increment(ref produced);
                     }
                 }, capacity))
        {
            consumed++;
            maxAhead = Math.Max(maxAhead, Interlocked.Read(ref produced) - consumed);
            if (consumed % 500 == 0) Thread.Sleep(5);   // un consommateur plus lent que la lecture
        }

        Assert.Equal(5_000, consumed);
        Assert.True(maxAhead <= capacity + 1, $"le producteur a pris {maxAhead} éléments d'avance");
    }

    [Fact]
    public void Stopping_early_stops_the_producer()
    {
        var stopped = new ManualResetEventSlim();

        foreach (var i in PushStream.Enumerate<int>(async (push, ct) =>
                 {
                     try
                     {
                         for (int n = 0; ; n++)
                         {
                             ct.ThrowIfCancellationRequested();
                             await push(n);
                         }
                     }
                     finally { stopped.Set(); }
                 }, capacity: 8))
        {
            if (i == 20) break;
        }

        Assert.True(stopped.Wait(TimeSpan.FromSeconds(5)), "le producteur tourne encore après l'arrêt du consommateur");
    }

    [Fact]
    public void A_producer_failure_reaches_the_consumer()
    {
        var seen = new List<int>();

        var ex = Assert.Throws<InvalidDataException>(() =>
        {
            foreach (var i in PushStream.Enumerate<int>(async (push, ct) =>
                     {
                         for (int n = 0; n < 3; n++) await push(n);
                         throw new InvalidDataException("fichier tronqué");
                     }, capacity: 8))
                seen.Add(i);
        });

        Assert.Equal("fichier tronqué", ex.Message);
        Assert.Equal([0, 1, 2], seen);
    }
}
