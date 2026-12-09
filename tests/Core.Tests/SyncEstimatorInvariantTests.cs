using Xunit;
using static DelayMeasure.Core.Tests.SyncReviewReproductionTests;

namespace DelayMeasure.Core.Tests;

public sealed class SyncEstimatorInvariantTests
{
    private const long NanosecondsPerMillisecond = 1_000_000;
    private const int CausalHistoryLimit = 4096;

    [Theory]
    [InlineData(17)]
    [InlineData(839)]
    [InlineData(4021)]
    public void ExpiredHighRttWitnessStillProvesRegressionInEveryDeliveryOrder(int seed)
    {
        var random = new Random(seed);
        var source = NewHistory();
        int offset = random.Next(-400, 400);
        int receive = random.Next(61000, 62000);
        int sendAfterWitness = receive + random.Next(10, 100);
        int serverSend = receive + offset - random.Next(1, 10);
        int backwardStamp = serverSend - random.Next(1, 100);
        SyncSample[] samples =
        [
            source.SampleMs(random.Next(0, 100), serverSend - 1, serverSend, receive),
            source.SampleMs(sendAfterWitness, backwardStamp, backwardStamp + 1, sendAfterWitness + 500),
            source.SampleMs(sendAfterWitness + 100, sendAfterWitness + 110 + offset,
                sendAfterWitness + 111 + offset, sendAfterWitness + 120),
        ];
        foreach (var order in DeliveryOrders(samples.Length, random))
        {
            var history = NewHistory();
            history.Now = new(history.Client, (sendAfterWitness + 501) * NanosecondsPerMillisecond);
            bool witnessSeen = false;
            bool regressionSeen = false;
            foreach (int i in order)
            {
                var status = history.Estimator.Add(samples[i]);
                witnessSeen |= i == 0;
                regressionSeen |= i == 1;
                if (witnessSeen && regressionSeen)
                    Assert.Equal(SyncSampleStatus.ClockRegression, status);
                else
                    Assert.NotEqual(SyncSampleStatus.ClockRegression, status);
            }
            AssertBlocked(history, ClockSyncStatus.ClockRegression);
        }
    }

    [Theory]
    [InlineData(17)]
    [InlineData(839)]
    [InlineData(4021)]
    public void ServerReversalInsideMatchedExchangeBlocksForAnySequenceRank(int seed)
    {
        var random = new Random(seed);
        foreach (int broken in new[] { 0, 2, 4 })
        {
            var history = NewHistory();
            var samples = Enumerable.Range(0, 5)
                .Select(i => MonotonicSample(history, random, i * 1000, 550)).ToArray();
            var original = samples[broken];
            samples[broken] = original with
            {
                T3 = new(history.Server, original.T2.Nanoseconds - random.Next(1, 30))
            };
            foreach (var order in DeliveryOrders(samples.Length, random))
            {
                var run = NewHistory();
                run.Now = samples[^1].T4;
                bool blocked = false;
                foreach (int i in order)
                {
                    var status = run.Estimator.Add(samples[i]);
                    blocked |= i == broken;
                    Assert.Equal(blocked, status == SyncSampleStatus.ClockRegression);
                }
                AssertBlocked(run, ClockSyncStatus.ClockRegression);
            }
        }
    }

    [Theory]
    [InlineData(17)]
    [InlineData(839)]
    [InlineData(4021)]
    public void MonotonicHistoriesWithOverlapsNeverInferAnOrderFromSequence(int seed)
    {
        var random = new Random(seed);
        var history = NewHistory();
        int offset = random.Next(-400, 400);
        var samples = new List<SyncSample>();
        for (int i = 0; i < 16; i++)
        {
            int start = 1000 * i;
            int lateServerReceive = start + random.Next(30, 50);
            int earlyServerReceive = start + random.Next(10, 20);
            // The later client send overtakes the earlier one at the server.
            samples.Add(history.SampleMs(start, lateServerReceive + offset,
                lateServerReceive + 1 + offset, start + 80));
            samples.Add(history.SampleMs(start + 5, earlyServerReceive + offset,
                earlyServerReceive + 1 + offset, start + 25));
        }
        foreach (var order in DeliveryOrders(samples.Count, random))
        {
            var run = NewHistory();
            run.Now = samples[^2].T4;
            foreach (int i in order)
            {
                Assert.NotEqual(SyncSampleStatus.ClockRegression, run.Estimator.Add(samples[i]));
                Assert.NotEqual(ClockSyncStatus.ClockRegression, run.Estimator.GetMap(out _));
            }
            for (int i = 16; i < 28; i++)
            {
                var sample = MonotonicSample(run, random, i * 1000, offset) with { Sequence = (ulong)(32 + i) };
                run.Accept(sample);
            }
            run.Ready();
        }
    }

    [Theory]
    [InlineData(17)]
    [InlineData(839)]
    [InlineData(4021)]
    public void FreshFitInSameEpochCannotForgetExpiredCausalEvidence(int seed)
    {
        var random = new Random(seed);
        var history = NewHistory();
        int offset = random.Next(-400, 400);
        int start = random.Next(0, 300);
        var witness = MonotonicSample(history, random, start, offset);
        history.Accept(witness);
        int lateSend = start + 100;
        var late = history.SampleMs(lateSend, start + offset - 1, start + offset, lateSend + 600);
        history.Now = new(history.Client, 70_000 * NanosecondsPerMillisecond);
        AssertBlocked(history, ClockSyncStatus.Stale);
        for (int i = 71; i < 83; i++)
            history.Accept(MonotonicSample(history, random, i * 1000, offset));
        history.Ready();

        Assert.Equal(SyncSampleStatus.ClockRegression, history.Estimator.Add(late));
        AssertBlocked(history, ClockSyncStatus.ClockRegression);
    }

    [Theory]
    [InlineData(17)]
    [InlineData(839)]
    [InlineData(4021)]
    public void ClientRestartsPreserveServerEvidenceAndOnlyNewServerEpochUnblocks(int seed)
    {
        var random = new Random(seed);
        var history = NewHistory();
        int offset = random.Next(-400, 400);
        var witness = MonotonicSample(history, random, random.Next(100, 300), offset);
        history.Accept(witness);
        int restarts = random.Next(2, 6);
        for (int epoch = 0; epoch < restarts; epoch++)
        {
            history.Now = new(new(EpochId(10 + epoch)), random.Next(0, 100));
            history.Estimator.Reset(history.Now.Epoch, history.Server);
        }
        var currentClient = history.Now.Epoch;
        var receive = new LocalTimestamp(currentClient, history.Now.Nanoseconds + 1000);
        var serverStamp = new ServerTimestamp(history.Server, witness.T3.Nanoseconds - random.Next(1, 100));
        history.Now = receive;
        var provesRegression = new SyncSample(0, receive, serverStamp, serverStamp, receive);
        Assert.Equal(SyncSampleStatus.ClockRegression, history.Estimator.Add(provesRegression));
        Assert.Throws<ArgumentException>(() => history.Estimator.Reset(currentClient, history.Server));
        history.Now = new(new(EpochId(20)), 0);
        Assert.Throws<ArgumentException>(() => history.Estimator.Reset(history.Now.Epoch, history.Server));
        history.Now = receive;
        AssertBlocked(history, ClockSyncStatus.ClockRegression);

        var newServer = new ServerClockEpoch(EpochId(21));
        history.Estimator.Reset(currentClient, newServer);
        AssertBlocked(history, ClockSyncStatus.WarmingUp);
        for (int i = 1; i <= 12; i++)
        {
            var sample = MonotonicSample(history, random, i * 1000, offset);
            history.Accept(sample with
            {
                T1 = new(currentClient, sample.T1.Nanoseconds),
                T2 = new(newServer, sample.T2.Nanoseconds),
                T3 = new(newServer, sample.T3.Nanoseconds),
                T4 = new(currentClient, sample.T4.Nanoseconds)
            });
        }
        Assert.Equal(newServer, history.Ready().ServerEpoch);
    }

    [Theory]
    [InlineData(17)]
    [InlineData(839)]
    [InlineData(4021)]
    public void HistoryLimitFailsClosedEvenWithAReadyFreshFit(int seed)
    {
        var random = new Random(seed);
        var history = NewHistory();
        int offset = random.Next(-400, 400);
        var old = Enumerable.Range(0, CausalHistoryLimit - 12)
            .Select(i => MonotonicSample(history, random, i * 10, offset)).ToArray();
        var order = Enumerable.Range(0, old.Length).ToArray();
        random.Shuffle(order);
        history.Now = new(history.Client, 102_000 * NanosecondsPerMillisecond);
        foreach (int index in order)
        {
            var status = history.Estimator.Add(old[index]);
            Assert.Contains(status, new[] { SyncSampleStatus.OutsideWindow, SyncSampleStatus.DuplicateOrReordered });
        }
        for (int i = 103; i < 115; i++)
            history.Accept(MonotonicSample(history, random, i * 1000, offset));
        history.Ready();

        for (int i = 115; i < 130; i++)
        {
            var newSample = MonotonicSample(history, random, i * 1000, offset);
            history.Now = newSample.T4;
            Assert.Equal(SyncSampleStatus.CausalHistoryFull, history.Estimator.Add(newSample));
            AssertBlocked(history, ClockSyncStatus.CausalHistoryFull);
        }
        Assert.Throws<ArgumentException>(() => history.Estimator.Reset(history.Client, history.Server));
        var prior = history.Now;
        history.Now = new(new(EpochId(30)), 0);
        Assert.Throws<ArgumentException>(() => history.Estimator.Reset(history.Now.Epoch, history.Server));
        history.Now = prior;
        AssertBlocked(history, ClockSyncStatus.CausalHistoryFull);
        history.Estimator.Reset(history.Client, new(EpochId(31)));
        AssertBlocked(history, ClockSyncStatus.WarmingUp);
    }

    private static ExchangeHistory NewHistory() => new(server: new(EpochId(1)), client: new(EpochId(2)));

    private static Guid EpochId(int id) => new(id, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);

    private static SyncSample MonotonicSample(ExchangeHistory history, Random random, int sendMs, int offsetMs)
    {
        int inbound = random.Next(1, 5);
        int processing = random.Next(0, 2);
        int outbound = random.Next(1, 5);
        return history.SampleMs(sendMs, sendMs + inbound + offsetMs,
            sendMs + inbound + processing + offsetMs, sendMs + inbound + processing + outbound);
    }

    private static IEnumerable<int[]> DeliveryOrders(int count, Random random)
    {
        var indices = Enumerable.Range(0, count).ToArray();
        yield return indices;
        yield return indices.Reverse().ToArray();
        if (count == 3)
        {
            yield return [0, 2, 1];
            yield return [1, 0, 2];
            yield return [1, 2, 0];
            yield return [2, 0, 1];
            yield break;
        }
        for (int i = 0; i < 6; i++)
        {
            var shuffled = (int[])indices.Clone();
            random.Shuffle(shuffled);
            yield return shuffled;
        }
    }

    private static void AssertBlocked(ExchangeHistory history, ClockSyncStatus expected)
    {
        Assert.Equal(expected, history.Estimator.GetMap(out var map));
        Assert.Null(map);
    }
}
