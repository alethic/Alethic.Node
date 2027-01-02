# Alethic.Node.AspNet

Node.js in an ASP.NET (System.Web) application on .NET Framework, over
[Alethic.Node](https://www.nuget.org/packages/Alethic.Node)'s pool: a pool that needs no container, work done for a
request from the engine's thread, JavaScript that fetches from the site it runs in, and an application's pages served
from System.Web routes. For components on Web Forms pages, see
[Alethic.Node.AspNet.Components](https://www.nuget.org/packages/Alethic.Node.AspNet.Components).

```shell
dotnet add package Alethic.Node.AspNet
dotnet add package Microsoft.JavaScript.LibNode.win-x64
```

LibNode 26 is 64-bit only: the site runs in a 64-bit application pool (`Enable 32-Bit Applications` off), and under
IIS Express in its 64-bit edition.

## The pool

`AspNetNode.Pool` works with no setup: it starts with one engine and adds others while they raise throughput, up to
32. Each engine loads its own copy of a module, state included. To change it, the `alethic.node.aspnet` section in
`web.config`:

```xml
<configSections>
  <section name="alethic.node.aspnet" type="Alethic.Node.AspNet.NodeSection, Alethic.Node.AspNet" />
</configSections>

<alethic.node.aspnet engineCount="2" />
```

`engineCount` is the most engines; with `mode="Fixed"`, it is how many there are. `minEngineCount`,
`maxConcurrencyPerEngine`, `acquireTimeout`, `libNodePath` and `baseDirectory` can be set there too.

A site with a container registers the pool in it, as a single instance with every option, and gives it to the package as
the application starts, before anything uses Node:

```csharp
AspNetNode.UsePool(services.GetRequiredService<NodeEnginePool>());
```

It comes before every other, and changes nothing else about the site. The site disposes of it as the application ends,
by disposing of the container.

The container can instead be ASP.NET's activator, which is asked for the pool where none was given:

```csharp
HttpRuntime.WebObjectActivator = new ContainerActivator(() => services);
```

ASP.NET then asks it for every handler and module, and, where `<httpRuntime targetFramework="4.7.2" />` or later is set,
for every page and control, so choose it for that, not for the pool alone. All of those can then take what is registered
in their constructors, and those with a constructor that takes nothing are made as before. A site whose activator should
not be asked for the pool sets `useWebObjectActivator="false"`.

## Work for a request

```csharp
var request = new NodeRequest(Context);
var html = await request.RunAsync(module, async exports =>
    (string)await ((JSPromise)request.Call(exports["render"], exports, props)).AsTask());
```

The work runs on an engine's thread. What it needs done as the request, with `HttpContext.Current` in place, it hands
back with `request.InvokeAsync(...)`, and the request's thread does it. `RunAsync` is for an `Async="true"` page;
`Run` blocks, for one that is not.

JavaScript called through `request.Call` can `fetch` the site, and the request answers it in process as the visitor,
through the site's own handler for the path: `GET` and `HEAD`, cookies, a text response.

## Pages from a `fetch` handler

```csharp
protected void Application_Start(object sender, EventArgs e)
{
    var app = new FetchRequestHandler(NodeModuleSource.FromFile(HostingEnvironment.MapPath("~/App_Data/app/app.cjs")));
    RouteTable.Routes.MapNode("about", app);
    RouteTable.Routes.MapNode("parks/{parkRef}", app);
}
```

The application is a CommonJS or ES module whose default export has a `fetch(request, env, ctx)` function;
[Alethic.Node.Http](https://www.nuget.org/packages/Alethic.Node.Http) says what it sees, and the same bundle serves
from ASP.NET Core. Its response is the site's, status included. Requests no route matches go on to the site's pages;
a catch-all route needs `RouteTable.Routes.Ignore("{resource}.axd/{*pathInfo}")` ahead of it.

## One Node per process

ASP.NET restarts an application in a new AppDomain of the same process. The new one starts engines of its own on the
Node already running, while the old one finishes its requests. A render that outlasts the old one's shutdown can end
the process, and a different version of LibNode needs the application pool recycled.
