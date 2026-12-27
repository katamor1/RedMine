using Planning.Redmine;
using Xunit;

namespace Planning.Tests;

public sealed class WriteBackTests : IDisposable
{
    private readonly DirectoryInfo temp = Directory.CreateTempSubdirectory("replan-tests-");
    private string Journal => Path.Combine(temp.FullName,"batch.json");
    public void Dispose() => temp.Delete(true);
    private static readonly TicketState A = new(101,12,1,0,1,new(2027,2,3),new(2027,2,4),6,DateTimeOffset.UnixEpoch);
    private static readonly TicketState B = A with { Id = 102, WorkerId = 2, Planned = null };
    private static readonly TicketChange[] Pair = [new(A,A with { WorkerId = 2, Planned = 8 }), new(B,B with { Planned = 4 })];

    private sealed class Server : ITicketGateway
    {
        public readonly Dictionary<int,TicketState> Tickets = new() { [101] = A, [102] = B };
        public readonly List<int> Writes = [];
        public Action<int>? AfterSend, BeforeRead;
        public Task<TicketState> ReadAsync(int id, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            BeforeRead?.Invoke(id);
            return Task.FromResult(Tickets[id]);
        }
        public Task PutAsync(TicketState before, TicketState after, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Writes.Add(before.Id);
            Tickets[before.Id] = after with { UpdatedOn = before.UpdatedOn.AddSeconds(1) };
            AfterSend?.Invoke(before.Id);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task AllPreflightChecksPrecedeWritesEvenForSameSecondConflicts()
    {
        var s = new Server();
        s.Tickets[B.Id] = B with { Progress = 10 };
        var rejected = await WriteBack.ApplyAsync(s, Pair, Journal, default);
        Assert.False(rejected.Success);
        Assert.Empty(s.Writes);
        Assert.False(WriteBack.Read(Journal).CanUndo);
        Assert.All(rejected.Entries, e => Assert.Equal(WriteState.Pending, e.State));
    }

    [Fact]
    public async Task PartialBatchCanRestoreOnlyConfirmedRows()
    {
        var s = new Server();
        s.AfterSend = id =>
        {
            Assert.True(WriteBack.Read(Journal).NeedsReview);
            s.Tickets[B.Id] = B with { Planned = 11 };
        };
        var result = await WriteBack.ApplyAsync(s,Pair,Journal,default);
        Assert.False(result.Success);
        Assert.True(result.CanUndo);
        Assert.Equal([101], s.Writes);
        s.AfterSend = null;
        var undone = await WriteBack.UndoAsync(s,Journal,default,result.Revision);
        Assert.True(undone.Success);
        Assert.Equal([101,101],s.Writes);
        Assert.Equal(A.WorkerId,s.Tickets[101].WorkerId);
        Assert.Equal(11,s.Tickets[102].Planned);
        Assert.False(undone.CanUndo);
    }

    [Fact]
    public async Task RestoreUsesReverseOrderAndRejectsStaleHistory()
    {
        var s = new Server();
        var done = await WriteBack.ApplyAsync(s, Pair, Journal, default);
        Assert.True(done.Success);
        Assert.False((await WriteBack.UndoAsync(s,Journal,default,"another revision")).Success);
        Assert.Equal(2,s.Writes.Count);
        Assert.True((await WriteBack.UndoAsync(s,Journal,default,done.Revision)).Success);
        Assert.False((await WriteBack.UndoAsync(s,Journal,default)).Success);
        Assert.Equal([101,102,102,101],s.Writes);
        Assert.Null(s.Tickets[102].Planned);
        Assert.All(WriteBack.Read(Journal).Entries, e => Assert.Equal(WriteState.Restored,e.State));
    }

    [Fact]
    public async Task ATimeoutAfterCommitIsNotRetriedOrBlindlyUndone()
    {
        var s = new Server { AfterSend = _ => throw new IOException("sensitive transport detail") };
        var result = await WriteBack.ApplyAsync(s,Pair,Journal,default);
        Assert.False(result.Success);
        Assert.True(WriteBack.Read(Journal).NeedsReview);
        Assert.False((await WriteBack.UndoAsync(s,Journal,default)).Success);
        Assert.DoesNotContain("sensitive",File.ReadAllText(Journal));
        Assert.Equal([101],s.Writes);
    }

    [Fact]
    public async Task CancellationAfterFirstResponseStillChecksTheCommittedItem()
    {
        using var stop = new CancellationTokenSource();
        var s = new Server { AfterSend = _ => stop.Cancel() };
        var batch = await WriteBack.ApplyAsync(s,Pair,Journal,stop.Token);
        Assert.False(batch.Success);
        Assert.True(batch.CanUndo);
        Assert.Equal([101],s.Writes);
    }

    [Fact]
    public async Task NoRequestForUnsafeChangesOrOccupiedJournal()
    {
        var s = new Server { BeforeRead = _ => throw new Exception("Unexpected request") };
        var bad = new TicketChange(A, A with { StatusId = 7 });
        Assert.False((await WriteBack.ApplyAsync(s,[bad],Journal,default)).Success);
        Assert.False((await WriteBack.ApplyAsync(s,[Pair[0],Pair[0]],Journal,default)).Success);
        Assert.False(File.Exists(Journal));
        File.WriteAllText(Journal,"owned by another operation");
        Assert.False((await WriteBack.ApplyAsync(s,Pair,Journal,default)).Success);
        Assert.Equal("owned by another operation",File.ReadAllText(Journal));
        Assert.Empty(s.Writes);
    }

    [Fact]
    public async Task DetectedServerSideCascadeIsNotMarkedSuccessful()
    {
        var s = new Server();
        s.AfterSend = id => { if (id == B.Id) s.Tickets[A.Id] = A with { Due = new(2027,2,7) }; };
        var batch = await WriteBack.ApplyAsync(s,Pair,Journal,default);
        Assert.False(batch.Success);
        Assert.True(batch.NeedsReview);
        Assert.False(batch.CanUndo);
    }

    [Fact]
    public async Task AServerIgnoringOneFieldBlocksTheRemainder()
    {
        var s = new Server();
        s.AfterSend = id => s.Tickets[id] = s.Tickets[id] with { WorkerId = A.WorkerId };
        var batch = await WriteBack.ApplyAsync(s,Pair,Journal,default);
        Assert.False(batch.Success);
        Assert.True(batch.NeedsReview);
        Assert.Equal([101],s.Writes);
    }
}
