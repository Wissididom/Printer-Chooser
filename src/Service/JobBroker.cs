namespace PrinterChooser.Service;

/// <summary>Holds jobs until an agent of the user who printed them is there to take them.</summary>
internal sealed class JobBroker
{
    private static readonly TimeSpan HoldTime = TimeSpan.FromHours(24);

    private sealed class HeldJob(PrintJob job)
    {
        public PrintJob Job => job;
        public AgentConnection? Agent;
        public bool Reported;
    }

    private readonly Lock _lock = new();
    private readonly List<HeldJob> _jobs = [];
    private readonly List<AgentConnection> _agents = []; // oldest first

    public JobBroker(IEnumerable<PrintJob> jobs)
    {
        foreach (var job in jobs) _jobs.Add(new HeldJob(job));
    }

    public void Add(PrintJob job)
    {
        lock (_lock) _jobs.Add(new HeldJob(job));
        Assign();
    }

    public void Connected(AgentConnection agent)
    {
        lock (_lock) _agents.Add(agent);
        Assign();
    }

    /// <summary>A job the agent had not finished goes back to waiting.</summary>
    public void Disconnected(AgentConnection agent)
    {
        lock (_lock)
        {
            _agents.Remove(agent);
            foreach (var held in _jobs.Where(j => j.Agent == agent)) held.Agent = null;
        }
        Assign();
    }

    /// <summary>The user has printed or canceled the job this agent was given.</summary>
    public void Finished(AgentConnection agent)
    {
        lock (_lock)
        {
            if (_jobs.Find(j => j.Agent == agent) is not { } held) return;
            _jobs.Remove(held);
            held.Job.Dispose();
        }
        Assign();
    }

    public void Expire()
    {
        lock (_lock)
        {
            foreach (var held in _jobs.Where(j => j.Agent is null && DateTime.UtcNow - j.Job.Received > HoldTime).ToList())
            {
                Log.Write($"deleting a job of \"{held.Job.Owner}\" that nobody asked for in time");
                _jobs.Remove(held);
                held.Job.Dispose();
            }
        }
        Assign(); // an account that could not be looked up before may be known by now
    }

    /// <summary>Gives waiting jobs to agents, one at a time each.</summary>
    private void Assign()
    {
        lock (_lock)
        {
            if (_agents.Count == 0) return;
            foreach (var held in _jobs.Where(j => j.Agent is null))
            {
                var owners = held.Job.Owner.Length == 0 ? [] : _agents.FindAll(a => a.Peer.Owns(held.Job.Owner));
                if (owners.Count == 0) continue;
                if (owners.Any(a => a.Peer.Id != owners[0].Peer.Id))
                {
                    // Better no dialog than somebody else's document.
                    if (!held.Reported) Log.Write($"holding a job: several users are called \"{held.Job.Owner}\"");
                    held.Reported = true;
                    continue;
                }
                var newest = owners[^1];
                if (_jobs.Any(j => j.Agent == newest)) continue;
                held.Agent = newest;
                newest.Send(held.Job);
            }
        }
    }
}
