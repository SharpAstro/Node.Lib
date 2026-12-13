# SharpAstro.Node.Hosting

The ASP.NET Core half of a per-user local node: Kestrel listening on the node's Unix domain socket (bound only by the
holder of the node's lock, and owner-only on Unix), an optional TCP listen that a local-only process never makes, and
one middleware that decides what a request from the network may do. Use it in the node process itself; a client of
the node takes [SharpAstro.Node](https://www.nuget.org/packages/SharpAstro.Node) alone and never carries ASP.NET.

```bash
dotnet add package SharpAstro.Node.Hosting
```

## Usage

```csharp
using Node.Lib;
using Node.Lib.Hosting;

var location = new NodeSocketLocation("myapp", "MYAPP_NODE_SOCKET");
var socketPath = location.Resolve(commandLineValue: null);
if (!NodeLock.TryAcquire(socketPath, out var held, out var refusal))
{
    Console.Error.WriteLine($"another node holds {socketPath}: {refusal.Message}");
    return;
}

using (held)
{
    var localOnly = LocalOnlyMode.Of("MYAPP_LOCAL_ONLY", toldOnTheCommandLine: args.Contains(LocalOnlyMode.Argument));
    var builder = WebApplication.CreateSlimBuilder(args);
    builder.WebHost.ConfigureKestrel(kestrel =>
    {
        kestrel.ListenOnNodeSocket(held);              // this machine, owner-only
        kestrel.ListenOnNodeNetwork(5170, localOnly);  // the network, unless local-only
    });
    var app = builder.Build();
    app.RestrictNodeSocketToItsOwner(held);
    app.UseNodeAccessGate(new NodeAccessPolicy
    {
        Classify = context => HttpMethods.IsGet(context.Request.Method) ? NodeRouteAccess.Open : NodeRouteAccess.Command,
        MayCommand = context => ValueTask.FromResult(NodeAccessGate.BearerToken(context) == "a-token-the-node-granted"),
        RefuseAsync = (context, access) => { context.Response.StatusCode = StatusCodes.Status403Forbidden; return Task.CompletedTask; },
    });
    app.MapGet("/status", () => "ok");
    app.Run();
}
```

- `ListenOnNodeSocket(held)` clears a socket file a dead node left and binds the socket. It takes the `NodeLock`, so
  nothing that does not hold the lock can clear or bind it.
- `ListenOnNodeNetwork(port, mode)` listens on every address only when `LocalOnlyMode` allows it, and says whether it did.
- `RestrictNodeSocketToItsOwner(held)` makes the socket owner-only on Unix once the node listens.
- `UseNodeAccessGate(policy)`: a request over the socket passes untouched; one from the network is let through or
  refused by the route's `NodeRouteAccess` (`Open`, `Command`, `ThisMachineOnly`) and the policy's `MayCommand`.

## Depends on

SharpAstro.Node (`NodeSocketLocation`, `NodeLock`, `LocalOnlyMode`) and the ASP.NET Core shared framework.

Up to 1.6 this package was `Node.Lib.Hosting`, now deprecated in favour of this id; the assembly and the
`Node.Lib.Hosting` namespace kept their names. More in the [Node.Lib repository](https://github.com/SharpAstro/Node.Lib).
