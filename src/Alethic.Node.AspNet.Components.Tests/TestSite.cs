using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web;
using System.Web.Hosting;

namespace Alethic.Node.AspNet.Components.Tests;

/// <summary>
/// A Web Forms site hosted for tests, in an AppDomain of its own, as IIS hosts one: its pages are compiled, and its
/// requests go through ASP.NET.
/// </summary>
sealed class TestSite : IDisposable
{

    const string WebConfig = """
        <configuration>
            <configSections>
                <section name="alethic.node.aspnet" type="Alethic.Node.AspNet.NodeSection, Alethic.Node.AspNet" />
            </configSections>
            <alethic.node.aspnet libNodePath="{libnode}" />
            <appSettings>
                <add key="ValidationSettings:UnobtrusiveValidationMode" value="None" />
            </appSettings>
            <system.web>
                <compilation debug="true" targetFramework="4.7.2" />
                <httpRuntime targetFramework="4.7.2" />
                <customErrors mode="Off" />
                <pages>
                    <controls>
                        <add tagPrefix="asp" namespace="System.Web.UI" assembly="System.Web.Extensions, Version=4.0.0.0, Culture=neutral, PublicKeyToken=31bf3856ad364e35" />
                        <add tagPrefix="node" namespace="Alethic.Node.AspNet.Components" assembly="Alethic.Node.AspNet.Components" />
                    </controls>
                </pages>
            </system.web>
            {runtime}
        </configuration>
        """;

    readonly string _directory;
    readonly Host _host;

    /// <summary>
    /// Starts a site.
    /// </summary>
    /// <param name="files">Its files, by their path from its root.</param>
    public TestSite(IReadOnlyDictionary<string, string> files)
    {
        _directory = Path.Combine(Path.GetTempPath(), "alethic-node-tests", "site-" + Guid.NewGuid().ToString("N"));

        // What the package needs, as a site has it, and the host here. Not the test platform, which ASP.NET would load too.
        var bin = AppDomain.CurrentDomain.BaseDirectory;
        Directory.CreateDirectory(Path.Combine(_directory, "bin"));
        foreach (var file in References(bin, typeof(Component).Assembly).Append(Path.GetFileName(typeof(Host).Assembly.Location)).Append("import.cjs"))
            File.Copy(Path.Combine(bin, file), Path.Combine(_directory, "bin", file));

        // The library stays where it is, since the process keeps it once it is loaded.
        var libnode = new[] { Path.Combine(bin, "runtimes", "win-x64", "native", "libnode.dll"), Path.Combine(bin, "libnode.dll") }.First(File.Exists);

        // The binding redirects are those the build wrote for the tests' executable.
        var config = AppDomain.CurrentDomain.SetupInformation.ConfigurationFile;
        var runtime = File.Exists(config) ? Regex.Match(File.ReadAllText(config), "<runtime>.*</runtime>", RegexOptions.Singleline).Value : "";
        File.WriteAllText(Path.Combine(_directory, "web.config"), WebConfig.Replace("{libnode}", libnode).Replace("{runtime}", runtime));

        foreach (var file in files)
            File.WriteAllText(Path.Combine(_directory, file.Key), file.Value);

        _host = (Host)ApplicationHost.CreateApplicationHost(typeof(Host), "/", _directory);
    }

    /// <summary>
    /// The files of an assembly and of those it refers to, and those refer to, that are in a directory.
    /// </summary>
    /// <param name="directory">The directory.</param>
    /// <param name="assembly">The assembly.</param>
    static HashSet<string> References(string directory, Assembly assembly)
    {
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Queue<AssemblyName>([assembly.GetName()]);
        while (pending.Count > 0)
        {
            var file = pending.Dequeue().Name + ".dll";
            if (File.Exists(Path.Combine(directory, file)) && files.Add(file))
                foreach (var reference in Assembly.ReflectionOnlyLoadFrom(Path.Combine(directory, file)).GetReferencedAssemblies())
                    pending.Enqueue(reference);
        }

        return files;
    }

    /// <summary>
    /// Asks for a page.
    /// </summary>
    /// <param name="page">The page, and its query string.</param>
    public Response Get(string page) => Send(page, null, false);

    /// <summary>
    /// Posts a page's form back.
    /// </summary>
    /// <param name="page">The page, and its query string.</param>
    /// <param name="from">The page as it was, whose hidden fields are posted.</param>
    /// <param name="partial">Whether it is posted as a <c>ScriptManager</c>'s script posts it.</param>
    /// <param name="fields">What else is posted.</param>
    public Response Post(string page, Response from, bool partial, params (string Name, string Value)[] fields)
    {
        var hidden = Regex.Matches(from.Body, "<input type=\"hidden\" name=\"([^\"]*)\" id=\"[^\"]*\" value=\"([^\"]*)\"").Cast<Match>()
            .Select(i => (Name: i.Groups[1].Value, Value: HttpUtility.HtmlDecode(i.Groups[2].Value)))
            .Where(i => fields.All(j => j.Name != i.Name));

        var body = string.Join("&", hidden.Concat(fields).Select(i => HttpUtility.UrlEncode(i.Name) + "=" + HttpUtility.UrlEncode(i.Value)));
        return Send(page, partial ? body + "&__ASYNCPOST=true" : body, partial);
    }

    /// <summary>
    /// Sends a request.
    /// </summary>
    Response Send(string page, string? body, bool partial)
    {
        var query = page.IndexOf('?');
        var answer = query < 0 ? _host.Process(page, "", body, partial) : _host.Process(page.Substring(0, query), page.Substring(query + 1), body, partial);
        var status = answer.IndexOf('|');
        return new Response(int.Parse(answer.Substring(0, status)), answer.Substring(status + 1));
    }

    /// <summary>
    /// Stops the site and deletes it, once its AppDomain has let go of its files, which takes it a while.
    /// </summary>
    public void Dispose()
    {
        _host.Stop();

        for (var i = 0; i < 100; i++)
        {
            try
            {
                Directory.Delete(_directory, true);
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(100);
            }
        }
    }

    /// <summary>
    /// What the site answered.
    /// </summary>
    /// <param name="status">The status.</param>
    /// <param name="body">The body.</param>
    public sealed class Response(int status, string body)
    {

        /// <summary>
        /// The status.
        /// </summary>
        public int Status { get; } = status;

        /// <summary>
        /// The body.
        /// </summary>
        public string Body { get; } = body;

    }

    /// <summary>
    /// The tests' way into the site's AppDomain.
    /// </summary>
    public sealed class Host : MarshalByRefObject
    {

        /// <summary>
        /// Processes a request, and answers with its status and body.
        /// </summary>
        /// <param name="page">The page.</param>
        /// <param name="query">The query string.</param>
        /// <param name="body">The form posted, or <see langword="null"/> for a GET.</param>
        /// <param name="partial">Whether it is a partial postback.</param>
        public string Process(string page, string query, string? body, bool partial)
        {
            using var output = new StringWriter();
            var request = new Request(page, query, output, body is null ? null : Encoding.UTF8.GetBytes(body), partial);
            HttpRuntime.ProcessRequest(request);
            request.Ended.WaitOne(TimeSpan.FromMinutes(1));
            return request.Status + "|" + output;
        }

        /// <summary>
        /// Shuts the site down.
        /// </summary>
        public void Stop() => HostingEnvironment.InitiateShutdown();

        /// <summary>
        /// Lives as long as the site.
        /// </summary>
        public override object? InitializeLifetimeService() => null;

    }

    /// <summary>
    /// A request, by a browser that runs scripts.
    /// </summary>
    sealed class Request(string page, string query, TextWriter output, byte[]? body, bool partial) : SimpleWorkerRequest(page, query, output)
    {

        /// <summary>
        /// The status answered.
        /// </summary>
        public int Status { get; private set; } = 200;

        /// <summary>
        /// Set when it is answered, which an asynchronous page is later.
        /// </summary>
        public ManualResetEvent Ended { get; } = new(false);

        /// <inheritdoc />
        public override string GetHttpVerbName() => body is null ? "GET" : "POST";

        /// <inheritdoc />
        public override byte[]? GetPreloadedEntityBody() => body;

        /// <inheritdoc />
        public override bool IsEntireEntityBodyIsPreloaded() => true;

        /// <inheritdoc />
        public override string? GetKnownRequestHeader(int index) => index switch
        {
            HeaderContentType when body is not null => "application/x-www-form-urlencoded",
            HeaderContentLength when body is not null => body.Length.ToString(),
            HeaderUserAgent => "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/140.0.0.0 Safari/537.36",
            _ => base.GetKnownRequestHeader(index),
        };

        /// <inheritdoc />
        public override string? GetUnknownRequestHeader(string name) => partial && name == "X-MicrosoftAjax" ? "Delta=true" : null;

        /// <inheritdoc />
        public override string[][]? GetUnknownRequestHeaders() => partial ? [["X-MicrosoftAjax", "Delta=true"]] : null;

        /// <inheritdoc />
        public override void SendStatus(int statusCode, string statusDescription) => Status = statusCode;

        /// <inheritdoc />
        public override void EndOfRequest()
        {
            base.EndOfRequest();
            Ended.Set();
        }

    }

}
