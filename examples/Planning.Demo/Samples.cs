namespace Planning.Examples;

public static class Samples
{
    public static DateOnly Day(int d) => new(2027, 2, d);
    internal static Period Slot(int d, int from, int to) => Period.On(Day(d), from, to);
    internal static Period[] FullDay(int d) => [Slot(d, 9, 12), Slot(d, 13, 16)];
    private static Period[] Weekdays() => Enumerable.Range(1, 28)
        .Where(d => Day(d).DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
        .SelectMany(FullDay).ToArray();
    private static Basis At(int d) => new(1, 1, 1, 1, new(2027, 2, d, 9, 0, 0, TimeSpan.FromHours(9)));

    public static Plan Standard() => new(
        At(3),
        [new("A", Day(9)), new("B", Day(9))],
        [
            new(1, Weekdays(), ["dev"], ExtraLimit: 4, Factors: new Dictionary<string, decimal> { ["dev"] = 1.2m }),
            new(2, Weekdays(), ["dev"], Factors: new Dictionary<string, decimal> { ["dev"] = .9m }),
            new(3, [.. FullDay(8), .. FullDay(9), .. FullDay(10)], ["review"]),
            .. Enumerable.Range(4, 12).Select(id => new Worker(id, Weekdays(), []))
        ],
        [
            new(101, "A", 1, new Estimate(36, 30, 50, true, Entries: [new(1, 1, Day(2), 16)],
                Confirmation: new(24, 1, Day(2)), Initial: 36), "dev", Day(1), Day(8)),
            new(102, "A", 3, new(6), "review", Day(9), Day(9), Earliest: Day(8)),
            new(201, "B", 1, new(4), "dev", Day(4), Day(4))
        ],
        [new(101, 102)],
        [
            new(102, Slot(9, 9, 12), BookingKind.Tentative),
            new(102, Slot(9, 13, 16), BookingKind.Tentative),
            new(201, Slot(4, 9, 12), BookingKind.Explicit),
            new(201, Slot(4, 13, 14), BookingKind.Explicit)
        ]);

    public static Move MoveB() => new(201, [Slot(9, 9, 12), Slot(9, 13, 14)]);

    internal static Plan WbsExample()
    {
        var plan = Standard();
        var extraDays = Enumerable.Range(0, plan.Days).Select(d => Day(3).AddDays(d))
            .Where(d => d > Day(28) && d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
            .SelectMany(d => new[] { Period.On(d,9,12), Period.On(d,13,16) }).ToArray();
        for (int i = 0; i < plan.Workers.Length; i++)
        {
            var worker = plan.Workers[i];
            plan.Workers[i] = worker with { Hours = [..worker.Hours, ..extraDays] };
        }
        foreach (var (person, code, coefficient) in new[] {
            (4,"survey",1m), (5,"design",0.75m), (6,"test",1m), (7,"review",1m), (8,"dev",1m) })
            plan.Workers[person-1] = plan.Workers[person-1] with
                { Skills = [code], Factors = new Dictionary<string,decimal> { [code] = coefficient } };
        return plan;
    }

    internal static Plan RiskExample()
    {
        var plan = WbsExample();
        var projects = new List<Project> { new("C",Day(5),Requested:Day(8)) };
        projects.AddRange(plan.Projects);
        var work = plan.Works.ToList();
        work.Add(new(601,"C",2,new(12,15),"dev",Day(3),Day(4)));
        work.Add(new(602,"C",6,new(6,6),"test",Day(3),Day(5)));
        int[] actual = [6,9,10,11,12,12,15,18,21,24];
        int entryId = 5000;
        for (int p=0; p<actual.Length; p++)
        {
            var cursor = new DateOnly(2026,3+p,2);
            var project = $"R{p+1:00}";
            int id = 2000 + p*10;
            void Completed(string skill, int worker, int planned, int spent)
            {
                var entries = new List<ActualEntry>();
                while (spent > 0)
                {
                    if (cursor.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
                    {
                        int chunk = Math.Min(spent,6);
                        entries.Add(new(entryId++,worker,cursor,chunk));
                        spent -= chunk;
                    }
                    cursor = cursor.AddDays(1);
                }
                work.Add(new(id++,project,worker,new(planned,planned,100,true,true,entries),
                    skill,entries[0].Day,entries[^1].Day,Finished:entries[^1].Day));
            }
            Completed("survey",4,6,6);
            Completed("design",5,6,6);
            Completed("dev",2,12,actual[p]);
            Completed("test",6,6,6);
            Completed("review",7,6,6);
            projects.Add(new(project,cursor));
        }
        return plan with { Projects = projects.ToArray(), Works = work.ToArray(), Links = [..plan.Links,new(601,602)] };
    }

    internal static Plan RankingExample()
    {
        var plan = RiskExample();
        plan.Workers[7] = plan.Workers[7] with
        {
            Factors = new Dictionary<string,decimal> { ["dev"] = 0.6m },
            ExtraLimit = 3, Offers = [new(8,[Slot(3,16,19)])]
        };
        // Each completed project has the same relative variation for both developers.
        var history = plan.Works.Where(w => w.Estimate.Completed && w.Skill=="dev").Select(w => w with
        {
            Id=w.Id+10000, WorkerId=8, Estimate=w.Estimate with
            { Entries=w.Estimate.Entries!.Select(e => e with { Id=e.Id+10000, WorkerId=8 }).ToArray() }
        });
        return plan with { Works = [..plan.Works,..history] };
    }

    internal static Plan CalibrationExample()
    {
        var plan = WbsExample();
        var history = new List<Work>();
        var projects = plan.Projects.ToList();
        string[] codes = ["survey","design","dev","test","review"];
        int[] workers = [4,5,2,6,7];
        decimal[] standard = [8,20,28,16,8];
        decimal[] coefficient = [1,0.9m,0.8m,1.2m,1];
        for (int p = 1; p <= 3; p++)
        {
            string project = "H" + p;
            var end = new DateOnly(2026,3+3*p,25);
            projects.Add(new(project,end));
            var cursor = end;
            for (int i = codes.Length-1; i >= 0; i--)
            {
                int id = 1000 + p*10 + i;
                decimal hours = standard[i]*p;
                decimal actual = hours*coefficient[i];
                var entries = new List<ActualEntry>();
                while (actual > 0)
                {
                    if (cursor.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
                    {
                        decimal chunk = Math.Min(6,actual);
                        entries.Add(new(id*100+entries.Count,workers[i],cursor,chunk));
                        actual -= chunk;
                    }
                    cursor = cursor.AddDays(-1);
                }
                var finish = entries[0].Day;
                entries.Reverse();
                history.Add(new(id,project,workers[i],
                    new(hours*1.1m,hours,100,true,true,Entries: entries),
                    codes[i],entries[0].Day,finish,Finished:finish));
            }
        }
        return plan with { Projects = projects.ToArray(), Works = [..plan.Works,..history] };
    }

    // Keep 24h of development on A. The last four hours now form a separate,
    // unstarted task so a substitute can help without a mid-task handover.
    internal static Plan DeliveryExample()
    {
        var plan = Standard();
        var current = plan.Works[0];
        plan.Works[0] = current with { Estimate = current.Estimate with
            { Confirmation = current.Estimate.Confirmation! with { Hours = 20 } } };
        plan.Workers[0] = plan.Workers[0] with { Offers = [
            new(1, [Slot(3,16,18)]), new(1, [Slot(5,16,18)]),
            new(1, [Slot(6,9,12),Slot(6,13,14)])] };
        plan.Workers[1] = plan.Workers[1] with { Factors = new Dictionary<string, decimal> { ["dev"] = 1.25m } };
        return plan with
        {
            Works = [..plan.Works,new(103,"A",1,new(4,4),"dev",Day(3),Day(8))],
            Links = [..plan.Links,new(103,102)]
        };
    }

    // C07 and V08 start two days earlier and have their own workers and projects.
    public static Plan Urgent() => new(
        At(1),
        [new("X", Day(8)), new("Y", Day(5))],
        [
            new(1, Weekdays(), ["dev"]),
            new(2, Weekdays(), ["test"]),
            new(3, [.. FullDay(3), .. FullDay(5), .. FullDay(8)], ["review"]),
            new(4, FullDay(5), ["review"])
        ],
        [
            new(301, "X", 1, new(12), "dev", Day(1), Day(2)),
            new(302, "X", 3, new(6), "review", Day(3), Day(3)),
            new(303, "X", 2, new(6), "test", Day(4), Day(4)),
            new(401, "Y", 3, new(6), "review", Day(5), Day(5))
        ],
        [new(301, 302), new(302, 303)],
        [new(401, Slot(5, 9, 12), BookingKind.Fixed), new(401, Slot(5, 13, 16), BookingKind.Fixed)]);

    public static Insert Rush() => new(new("Z", Day(2), Priority: 10),
        new(501, "Z", 1, new(12), "dev", Day(1), Day(2), Urgent: true));
}
