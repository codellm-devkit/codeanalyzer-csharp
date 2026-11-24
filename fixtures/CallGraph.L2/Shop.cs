using System;
using System.Collections.Generic;
using System.Linq;

namespace CallGraph.L2;

// Enterprise-shaped L2 fixture: interface dispatch (DI-style), constructor calls,
// delegate invocation, extension methods, BCL externals, repeated calls (weight).

public interface IRepository
{
    void Save(string entity);
}

public sealed class SqlRepository : IRepository
{
    public void Save(string entity) => Console.WriteLine($"saved {entity}");
}

public static class StringExtensions
{
    public static string Shout(this string s) => s.ToUpper();
}

public sealed class OrderService
{
    private readonly IRepository _repo;
    private readonly Action<string> _log;

    // Constructor call target: new SqlRepository() resolves to SqlRepository..ctor.
    public OrderService()
    {
        _repo = new SqlRepository();
        _log = Console.WriteLine;
    }

    // Interface dispatch: _repo.Save binds to IRepository.Save (is_virtual), not the override.
    public void Place(string order)
    {
        _repo.Save(order);          // virtual/interface
        _repo.Save(order);          // again → weight 2 on the same (src,dst)
        _log(order);                // delegate invocation → is_dynamic, no edge
        var loud = order.Shout();   // extension method → StringExtensions.Shout
        Console.WriteLine(loud);    // BCL external
    }
}
