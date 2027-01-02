using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web;
using System.Web.UI;
using System.Web.UI.WebControls;

namespace Alethic.Node.AspNet.Components;

/// <summary>
/// Hosts a JavaScript component on a Web Forms page.
/// </summary>
/// <remarks>
/// Renders an element, and a script that imports a module, <see cref="Module"/>, or, where it has none, takes the
/// page's global scope as the module; finds the component in it by <see cref="Name"/>; and places it in the element with
/// the module's <c>outlet</c> function, which renders it however the module chooses. The page links the module's
/// stylesheet, where it has one, as it links any other.
///
/// The component's props are <see cref="Props"/>: declared in markup with nested <see cref="ComponentProp"/>s, which
/// build it on <c>Init</c>, as an <c>asp:ListItem</c> builds a list's items, and changed from code from there on. Props
/// are data, kept in view state where code changed them, and callbacks: a <see cref="ComponentCallback"/> in markup, or
/// a <see cref="ComponentCommand"/> from code, which the component receives as a function raising a command by name, as
/// a button's <c>CommandName</c> raises its container's command. The browser dispatches on the name in <see
/// cref="OnClientCommand"/>, whose returning <see langword="false"/> cancels the rest, and the page in its handler of
/// <see cref="Command"/>, to which the command posts back; inside an <see cref="UpdatePanel"/> the postback is a
/// partial one, as for any control in it.
///
/// What does this in the browser is one script, <c>Components.js</c>, which the page is given once through
/// <c>WebResource.axd</c>; each control writes only a call to it, with its own data. It knows a component by its
/// control: placed again, as after a partial postback that renders the control, the component is updated with its new
/// element and props where the module's <c>outlet</c> gave it a way to be, and placed anew otherwise; and it is removed
/// when its element leaves the page with nothing in its place. The module need not watch the page.
///
/// On a page with a <see cref="ScriptManager"/> the control's call is registered with it rather than written after the
/// element, so that a control inside an <see cref="UpdatePanel"/> places its component again after a partial postback:
/// the panel's new markup arrives without running the scripts in it, but registered scripts run. That is also why the
/// module is imported with <c>import()</c> from a classic script, not by a module script.
///
/// Where there is a server module, <see cref="ServerModule"/>, the page's components are also rendered to HTML on the
/// server, on Node embedded in the worker process, once the page's <c>PreRender</c> is complete: each found in the
/// module by <see cref="Name"/>, and rendered by the module's <c>render</c>, one after another, with the same
/// <c>page</c> object for all those on the page that share the module. Each control sends its component's HTML inside
/// its element, for the module in the browser to replace or hydrate. A command the component raises while it renders on the
/// server raises <see cref="Command"/> there and then, in the page's own request. On a page that is <c>Async="true"</c>
/// the render is an async page task, and a command may be answered asynchronously; on any other the request blocks
/// while it renders, and a command answered asynchronously fails.
///
/// A prop may also be content of the page: a <see cref="ComponentProp"/> with markup or controls in it. What is directly
/// in the control, other than its props, is the prop <c>children</c>. The component says where it goes. It stays the
/// page's: Web Forms renders it into the component's HTML, in an element of its own, and in the browser the module is
/// given that element, to leave where it is. Its controls keep their ids, view state and events, and what they post back
/// is posted as it would be without the component around them.
///
/// Nothing that fails is passed over. What the component throws while it renders on the server, or a promise of one of
/// its callbacks it rejects without catching, is a <see cref="ComponentRenderException"/> thrown from this control's
/// render; what stops the server render as a whole, or a module that is not built, fails the page. Either reaches the
/// page's error handling as any control's or page's failure does. A component given content is the exception,
/// since that may be the whole page: where it throws, or does not place its content exactly once, the content is sent
/// without it, <see cref="ServerRenderFailed"/> is raised, and the browser renders the component.
///
/// Where the modules are is the site's to say: on each control, or for every control at once in a skin of the site's
/// theme.
/// </remarks>
[ParseChildren(false)]
[PersistChildren(true)]
[ControlBuilder(typeof(ComponentPropsBuilder))]
public class Component : WebControl, IPostBackEventHandler
{

    /// <summary>
    /// The name of the script that places the components, embedded in this assembly and served through
    /// <c>WebResource.axd</c>.
    /// </summary>
    internal const string ScriptResource = "Alethic.Node.AspNet.Components.Components.js";

    /// <summary>
    /// The page's server renders, by the server module each is for: the controls each renders in one call.
    /// </summary>
    static readonly object ServerRendersKey = new();

    /// <summary>
    /// The prop that content directly in the control is.
    /// </summary>
    const string ChildrenKey = "children";

    /// <summary>
    /// The props as the markup declared them, against which <see cref="SaveViewState"/> tells whether code changed
    /// them.
    /// </summary>
    string? _declaredProps;

    /// <summary>
    /// The control's call to the script that places the component, once <see cref="OnPreRender"/> has made it, where no
    /// <see cref="ScriptManager"/> took it.
    /// </summary>
    string? _outletScript;

    /// <summary>
    /// The component's HTML, rendered on the server, where it was.
    /// </summary>
    string? _serverHtml;

    /// <summary>
    /// What the component threw while it rendered on the server, which the control's render throws.
    /// </summary>
    ComponentRenderError? _serverError;

    /// <summary>
    /// The content the markup's props declare, by its key.
    /// </summary>
    readonly Dictionary<string, ComponentContent> _declaredContents = [];

    /// <summary>
    /// What the component is given, once <see cref="OnPreRender"/> has settled it: <see cref="Props"/>, and what is
    /// directly in the control.
    /// </summary>
    ComponentObject? _given;

    /// <summary>
    /// The content in what the component is given, in order.
    /// </summary>
    List<ComponentContent> _contents = [];

    /// <summary>
    /// What makes the comments that stand for the content, in the component's server-rendered HTML, unguessable, so that
    /// nothing the component was given can pass for one.
    /// </summary>
    readonly string _contentToken = Guid.NewGuid().ToString("N");

    /// <summary>
    /// Initializes a new instance, rendering a <c>div</c>.
    /// </summary>
    public Component()
        : base(HtmlTextWriterTag.Div)
    {

    }

    /// <summary>
    /// The component to place: an export of the module, or a dotted path through one, as <c>Catalog.ProductCard</c>,
    /// read in <see cref="Module"/> in the browser and in <see cref="ServerModule"/> on the server.
    /// </summary>
    public string? Name { get; set; }

    /// <summary>
    /// The component's props: built from the markup's <see cref="ComponentProp"/>s on <c>Init</c>, and changed from
    /// code from there on — <c>Props["title"] = "Pipettes"</c>, <c>Props["onSelect"] = new
    /// ComponentCommand("Select")</c>. Kept in view state where code changed them, on the same terms as any other
    /// property of a control.
    /// </summary>
    public ComponentObject Props { get; private set; } = new();

    /// <summary>
    /// JavaScript that evaluates to the function the browser calls with each command the component raises: its name and
    /// its arguments. Returning <see langword="false"/> from it keeps the command from posting back, as from a button's
    /// <c>OnClientClick</c>; otherwise every command posts back. Evaluated each time a command is raised, so the
    /// function may be defined anywhere on the page.
    /// </summary>
    public string? OnClientCommand { get; set; }

    /// <summary>
    /// The browser's module: an ES module exporting <c>outlet</c>, and the component <see cref="Name"/> names. A path
    /// from the application's root, <c>~/</c>, must be there, and is stamped with the file's write time so that a new
    /// build is not served from a browser's cache; any other URL or specifier is imported as it is. Where it is not
    /// set, the module is the page's global scope: <c>outlet</c> and the component are what the page's own scripts put
    /// there, before the control's script runs, at the end of the form.
    /// </summary>
    public string? Module { get; set; }

    /// <summary>
    /// Attributes for the <c>script</c> element that places the component, as HTML: for a site whose filters rewrite
    /// inline scripts and must be told to leave this one alone. None unless set.
    /// </summary>
    public string? ScriptAttributes { get; set; }

    /// <summary>
    /// The server's module: a CommonJS file exporting <c>render</c>, and the component <see cref="Name"/> names,
    /// somewhere nothing serves it, which Node embedded in the worker process <c>require</c>s. A path from the
    /// application's root, <c>~/</c>, or an absolute one, which must be there. The component renders only in the browser
    /// where this is not set.
    /// </summary>
    public string? ServerModule { get; set; }

    /// <summary>
    /// Whether the component renders on the server, where there is a server module. <see langword="true"/> unless set.
    /// </summary>
    public bool ServerRender { get; set; } = true;

    /// <summary>
    /// How long the page waits for its components to render on the server before it fails; the longest of the controls'
    /// where several share a render. Ten seconds unless set.
    /// </summary>
    public TimeSpan ServerRenderTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Raised for each command the component raises: posted back from the browser, or, during a server render, there
    /// and then. Dispatch on <see cref="CommandEventArgs.CommandName"/>. The command then bubbles, as a button's does,
    /// so a container such as a <c>Repeater</c> raises it as its item command too.
    /// </summary>
    public event EventHandler<ComponentCommandEventArgs>? Command;

    /// <summary>
    /// Raised where a component given content of the page failed to render on the server: it threw, or did not place its
    /// content exactly once. The page goes on with the content alone, and the browser renders the component. Throw the
    /// exception from a handler to fail the page instead.
    /// </summary>
    public event EventHandler<ComponentRenderFailedEventArgs>? ServerRenderFailed;

    /// <summary>
    /// Builds <see cref="Props"/> from the markup.
    /// </summary>
    /// <param name="e">The event's arguments.</param>
    protected override void OnInit(EventArgs e)
    {
        base.OnInit(e);
        DeclareProps();
    }

    /// <summary>
    /// Binds the control and its props, then builds <see cref="Props"/> from the markup again, since a bound value is
    /// only there from now. Rebinding resets what code changed, as it does a bound control's values. What binding set
    /// differs from what the markup declared, so it is kept in view state, as a bound property of any control is: a
    /// control a <c>Repeater</c> makes again on a postback, without binding it, has its bound props back.
    /// </summary>
    public override void DataBind()
    {
        base.DataBind();
        BuildProps();
    }

    /// <summary>
    /// Builds <see cref="Props"/> from the props the markup declares, and remembers them as declared.
    /// </summary>
    void DeclareProps()
    {
        BuildProps();
        _declaredProps = Props.ToJson();
    }

    /// <summary>
    /// Builds <see cref="Props"/> from the markup.
    /// </summary>
    void BuildProps()
    {
        Props = ComponentProp.Build(new ComponentObject(), this);

        _declaredContents.Clear();
        foreach (var content in Contents(Props))
            _declaredContents[content.Key] = content;
    }

    /// <summary>
    /// Restores the control's view state, and <see cref="Props"/> with it where code had changed them.
    /// </summary>
    /// <param name="savedState">What <see cref="SaveViewState"/> saved.</param>
    protected override void LoadViewState(object? savedState)
    {
        var state = (Pair?)savedState;
        base.LoadViewState(state?.First);

        if (state?.Second is string props)
            Props = (ComponentObject)ComponentValue.Parse(props, _declaredContents);
    }

    /// <summary>
    /// Saves the control's view state, and <see cref="Props"/> with it as JSON where code changed them from what the
    /// markup declared.
    /// </summary>
    /// <returns>The base state and the props, or <see langword="null"/> where there is neither.</returns>
    protected override object? SaveViewState()
    {
        var state = base.SaveViewState();
        var props = Props.ToJson();
        if (props == _declaredProps)
            props = null;

        return state is null && props is null ? null : new Pair(state, props);
    }

    /// <summary>
    /// Adds the element's attributes, always including its id.
    /// </summary>
    /// <param name="writer">The writer the element is rendered to.</param>
    protected override void AddAttributesToRender(HtmlTextWriter writer)
    {
        // The script finds the element by its id, which WebControl writes only when the control was given one.
        if (ID is null)
            writer.AddAttribute(HtmlTextWriterAttribute.Id, ClientID);

        base.AddAttributesToRender(writer);
    }

    /// <summary>
    /// Makes the script that places the component, and registers it with the page's <see cref="ScriptManager"/> where
    /// there is one; enlists the control in the page's server render where there is one.
    /// </summary>
    /// <param name="e">The event's arguments.</param>
    /// <exception cref="InvalidOperationException">There is no <see cref="Name"/>, or no client.</exception>
    protected override void OnPreRender(EventArgs e)
    {
        base.OnPreRender(e);

        if (string.IsNullOrEmpty(Name))
            throw new InvalidOperationException($"Component '{ID}' needs a Name, the name of an export of the client.");

        Give();

        // The script that places the components, once for the page, and the control's call to it: the module to import,
        // where there is one, the component's name, and the props as data, each callback its command's object.
        var module = string.IsNullOrEmpty(Module) ? null : Url(Module!)
            ?? throw new InvalidOperationException($"Component '{ID}': the module is not built: there is no {Module}.");

        var options = "{\"id\":" + ToScript(ClientID) +
            ",\"target\":" + ToScript(UniqueID) +
            ",\"module\":" + ToScript(module) +
            ",\"source\":" + ToScript(string.IsNullOrEmpty(Module) ? null : Module) +
            ",\"name\":" + ToScript(Name!.Split('.')) +
            ",\"props\":" + _given!.ToJson() +
            (_contents.Count == 0 ? "" : ",\"content\":" + ToScript(_contents.Select(i => i.Key))) +
            (Surrounding() is Component surrounding ? ",\"within\":" + ToScript(surrounding.ClientID) : "") +
            (_contents.Count > 0 && TriggeredPanel() is UpdatePanel panel ? ",\"panel\":" + ToScript(panel.UniqueID) : "") + "}";

        // OnClientCommand is the page's own JavaScript, so it is passed as a function rather than as data.
        var onClientCommand = string.IsNullOrEmpty(OnClientCommand) ? "" : ", function (name, args) { return (" + OnClientCommand + ")(name, args); }";
        var attributes = string.IsNullOrWhiteSpace(ScriptAttributes) ? "" : " " + ScriptAttributes!.Trim();
        _outletScript = "<script" + attributes + ">AlethicNodeComponents.place(" + options + onClientCommand + ");</script>";

        // What a command posts back with.
        Page.ClientScript.GetPostBackEventReference(this, "");

        if (ScriptManager.GetCurrent(Page) is ScriptManager scriptManager)
        {
            ScriptManager.RegisterClientScriptResource(this, typeof(Component), ScriptResource);
            ScriptManager.RegisterStartupScript(this, typeof(Component), ClientID, _outletScript, false);
            _outletScript = null;

            // Its commands post back partially wherever it is, as an AJAX control's do: a full postback would replace the
            // component that asked before its answer came back. Not registered where it has content, since everything
            // inside a registered control posts back partially too: the script asks for the partial postback itself.
            if (_contents.Count == 0)
                scriptManager.RegisterAsyncPostBackControl(this);
        }
        else
        {
            Page.ClientScript.RegisterClientScriptResource(typeof(Component), ScriptResource);
        }

        if (ServerRender && ServerModuleFile() is string serverModule)
            Enlist(serverModule);
    }

    /// <summary>
    /// Settles what the component is given: the props, and what is directly in the control as one more.
    /// </summary>
    /// <exception cref="InvalidOperationException">There are children both in the control and in its props.</exception>
    void Give()
    {
        _given = Props;
        if (ComponentContent.IsIn(this))
        {
            if (Props.ContainsKey(ChildrenKey))
                throw new InvalidOperationException($"Component '{ID}' has content, which is its prop '{ChildrenKey}', and declares that prop as well.");

            _given = new ComponentObject();
            foreach (var pair in Props)
                _given[pair.Key] = pair.Value;

            _given[ChildrenKey] = new ComponentContent(ChildrenKey, this);
        }

        _contents = Contents(_given).Distinct().ToList();

        // Content that code took out of the props is not on the page, and so what is in it is not prepared for it.
        foreach (var content in _declaredContents.Values)
            ((ComponentProp)content.Container).IsLeftOut = _contents.Contains(content) == false;
    }

    /// <summary>
    /// The content in props.
    /// </summary>
    /// <param name="value">The props, or a value in them.</param>
    static IEnumerable<ComponentContent> Contents(ComponentValue value)
    {
        return value switch
        {
            ComponentContent content => [content],
            ComponentObject obj => obj.SelectMany(i => Contents(i.Value)),
            ComponentArray array => array.SelectMany(Contents),
            _ => [],
        };
    }

    /// <summary>
    /// The nearest component whose content this control is in. Controls are prepared from the outside in, so it has
    /// its content by now.
    /// </summary>
    Component? Surrounding()
    {
        for (var at = Parent; at is not null; at = at.Parent)
            if (at is Component { _contents.Count: > 0 } component)
                return component;

        return null;
    }

    /// <summary>
    /// The panel a command of the component updates: the nearest it is in, where that one's children trigger it.
    /// </summary>
    UpdatePanel? TriggeredPanel()
    {
        for (var at = Parent; at is not null; at = at.Parent)
            if (at is UpdatePanel panel)
                return panel.ChildrenAsTriggers ? panel : null;

        return null;
    }

    /// <summary>
    /// Adds the control to the page's server render for its module, starting one where this is the first.
    /// </summary>
    /// <param name="serverModule">The server module's file.</param>
    void Enlist(string serverModule)
    {
        if (Context.Items[ServerRendersKey] is not Dictionary<string, ServerRenderGroup> renders)
            Context.Items[ServerRendersKey] = renders = new Dictionary<string, ServerRenderGroup>(StringComparer.OrdinalIgnoreCase);

        if (renders.TryGetValue(serverModule, out var group))
        {
            group.Add(this);
            return;
        }

        renders[serverModule] = group = new ServerRenderGroup(NodeModuleSource.FromFile(serverModule));
        group.Add(this);

        // On an asynchronous page, an async page task, which the page awaits after PreRender, so that a command may be
        // answered asynchronously. On any other, once PreRender is complete, the request blocking.
        var page = Page;
        var context = Context;
        if (page.IsAsync)
            page.RegisterAsyncTask(new PageAsyncTask(() => RenderOnServerAsync(context, group)));
        else
            page.PreRenderComplete += (sender, args) => RenderOnServer(context, group);
    }

    /// <summary>
    /// Renders every component on the page that is to render on the server, in one call, now that the page has settled
    /// what each is given.
    /// </summary>
    /// <remarks>
    /// What a component throws comes back as its control's error, thrown when the control renders. What stops the
    /// render as a whole — Node not available here, the render timing out — is thrown from here, and fails the page, as
    /// any page's failure to render does.
    /// </remarks>
    /// <param name="context">The page's request.</param>
    /// <param name="group">The controls whose components the module renders.</param>
    static async Task RenderOnServerAsync(HttpContext context, ServerRenderGroup group)
    {
        Rendered(group.Controls, await ComponentServerRender.RenderAsync(
            new NodeRequest(context),
            AspNetNode.Pool,
            group.Module,
            group.Controls.Select(i => i.Outlet(true)).ToList(),
            group.Timeout));
    }

    /// <summary>
    /// Renders every component on the page that is to render on the server, as <see cref="RenderOnServerAsync"/> does,
    /// for a page that is not asynchronous: a command may only be answered synchronously.
    /// </summary>
    /// <param name="context">The page's request.</param>
    /// <param name="group">The controls whose components the module renders.</param>
    static void RenderOnServer(HttpContext context, ServerRenderGroup group)
    {
        Rendered(group.Controls, ComponentServerRender.Render(
            new NodeRequest(context),
            AspNetNode.Pool,
            group.Module,
            group.Controls.Select(i => i.Outlet(false)).ToList(),
            group.Timeout));
    }

    /// <summary>
    /// The server module's file, where the component renders on the server: none where <see cref="ServerModule"/> is
    /// not set.
    /// </summary>
    /// <exception cref="InvalidOperationException">A server module set on the control is not there.</exception>
    string? ServerModuleFile()
    {
        if (string.IsNullOrWhiteSpace(ServerModule))
            return null;

        var path = ServerModule!;
        var file = path.StartsWith("~/", StringComparison.Ordinal) ? Context.Server.MapPath(path) : path;
        return File.Exists(file) ? file : throw new InvalidOperationException($"Component '{ID}': the server module is not built: there is no {path}.");
    }

    /// <summary>
    /// This control, as the server render takes it.
    /// </summary>
    /// <param name="isAsync">Whether the page is asynchronous, so that a command may be answered
    /// asynchronously.</param>
    internal ComponentOutlet Outlet(bool isAsync)
    {
        return new ComponentOutlet(ClientID, Name!, _given ?? Props, (name, args) =>
        {
            var e = RaiseCommand(name, args, true);
            if (isAsync == false && e.Result is Task task && task.IsCompleted == false)
                throw new InvalidOperationException($"Component '{ID}': the command '{name}' answers asynchronously, which needs its page to be Async=\"true\".");

            return ResultJsonAsync(e.Result);
        }, content => $"<!--node-content:{_contentToken}:{_contents.IndexOf(content)}-->");
    }

    /// <summary>
    /// Gives each control what became of its component.
    /// </summary>
    /// <param name="controls">The controls.</param>
    /// <param name="rendered">What became of each component, by its element's id.</param>
    static void Rendered(List<Component> controls, IReadOnlyDictionary<string, ComponentRendered> rendered)
    {
        foreach (var control in controls)
        {
            var result = rendered[control.ClientID];
            control._serverHtml = result.Html;
            control._serverError = result.Error;

            if (control._contents.Count > 0)
                control.CheckContent();
        }
    }

    /// <summary>
    /// Where the component failed, or did not place its content exactly once, leaves the content to be sent without it,
    /// and raises <see cref="ServerRenderFailed"/>.
    /// </summary>
    void CheckContent()
    {
        if (_serverHtml is not null)
        {
            var placed = Split(_serverHtml).Select(i => i.Content).ToList();
            foreach (var content in _contents)
            {
                var count = placed.Count(i => i == content);
                if (count != 1)
                    _serverError ??= new ComponentRenderError() { Message = count == 0 ? $"It did not place its content '{content.Key}'." : $"It placed its content '{content.Key}' {count} times." };
            }
        }

        if (_serverError is null)
            return;

        var exception = Failure(_serverError);
        _serverHtml = null;
        _serverError = null;

        Trace.TraceError("Alethic.Node.AspNet.Components: {0}", exception);
        ServerRenderFailed?.Invoke(this, new ComponentRenderFailedEventArgs(exception));
    }

    /// <summary>
    /// The exception for what the component threw on the server.
    /// </summary>
    /// <param name="error">What it threw.</param>
    ComponentRenderException Failure(ComponentRenderError error)
    {
        return new ComponentRenderException(Name!, ID, error.Message, error.Stack, error.ComponentStack, error.Exception);
    }

    /// <summary>
    /// Raises the command the browser posted back.
    /// </summary>
    /// <remarks>
    /// Not validated against the arguments the page rendered, as the stock controls' postbacks are: the arguments are
    /// whatever the component called its callback with. The name is: only a command the props hold can be raised.
    /// </remarks>
    /// <param name="eventArgument">The command's name and arguments, as JSON.</param>
    /// <exception cref="InvalidOperationException">The command answers asynchronously on a page that is
    /// not.</exception>
    public void RaisePostBackEvent(string eventArgument)
    {
        var posted = JsonSerializer.Deserialize<PostedCommand>(eventArgument, ComponentValue.WebOptions)
            ?? throw new InvalidOperationException($"Component '{ID}' was posted no command.");
        var e = RaiseCommand(posted.Name ?? "", posted.Args, false);

        // The result goes back with a partial postback, to the promise the component's callback answered with. A full
        // postback replaces the page, and nobody is left to hear it.
        var scriptManager = ScriptManager.GetCurrent(Page);
        if (e.Result is null || scriptManager is null || scriptManager.IsInAsyncPostBack == false)
            return;

        if (e.Result is Task task && task.IsCompleted == false)
        {
            if (Page.IsAsync == false)
                throw new InvalidOperationException($"Component '{ID}': the command '{e.CommandName}' answers asynchronously, which needs its page to be Async=\"true\".");

            Page.RegisterAsyncTask(new PageAsyncTask(async () => scriptManager.RegisterDataItem(this, await ResultJsonAsync(e.Result) ?? "null")));
            return;
        }

        scriptManager.RegisterDataItem(this, ResultJsonAsync(e.Result).GetAwaiter().GetResult() ?? "null");
    }

    /// <summary>
    /// Raises a command the component raised, where the props hold it: the control's <see cref="Command"/>, then up
    /// through its containers, as a button's command bubbles.
    /// </summary>
    /// <param name="name">The command's name.</param>
    /// <param name="args">What the component called the callback with.</param>
    /// <param name="isServerRender">Whether it was raised while the component rendered on the server.</param>
    /// <exception cref="InvalidOperationException">The props hold no such command.</exception>
    internal ComponentCommandEventArgs RaiseCommand(string name, IReadOnlyList<JsonElement>? args, bool isServerRender)
    {
        if (Commands(Props).Contains(name) == false)
            throw new InvalidOperationException($"Component '{ID}' has no command '{name}'.");

        var e = new ComponentCommandEventArgs(name, args, isServerRender);
        Command?.Invoke(this, e);
        RaiseBubbleEvent(this, e);
        return e;
    }

    /// <summary>
    /// A command's result as JSON: awaited, where it is a task, and read as props are.
    /// </summary>
    /// <param name="result">The result, or a task of it.</param>
    /// <returns>The result as JSON, or <see langword="null"/> for none.</returns>
    static async Task<string?> ResultJsonAsync(object? result)
    {
        if (result is Task task)
        {
            await task;

            // Task<T>'s result, where it has one; a plain Task has none.
            var type = task.GetType();
            result = type.IsGenericType && type.GetGenericArguments()[0].Name != "VoidTaskResult"
                ? type.GetProperty(nameof(Task<object>.Result))!.GetValue(task)
                : null;
        }

        return result is null ? null : ComponentValue.FromObject(result).ToJson();
    }

    /// <summary>
    /// The names of the commands in props.
    /// </summary>
    /// <param name="value">The props, or a value in them.</param>
    static IEnumerable<string> Commands(ComponentValue value)
    {
        return value switch
        {
            ComponentCommand command => [command.CommandName],
            ComponentObject obj => obj.SelectMany(i => Commands(i.Value)),
            ComponentArray array => array.SelectMany(Commands),
            _ => [],
        };
    }

    /// <summary>
    /// Renders the element, and, where no <see cref="ScriptManager"/> took it, the script that places the component.
    /// </summary>
    /// <param name="writer">The writer to render to.</param>
    /// <exception cref="ComponentRenderException">The component failed to render on the server.</exception>
    protected override void Render(HtmlTextWriter writer)
    {
        // What the component threw on the server, thrown here, from the control's own render, as any control's failure to
        // render is.
        if (_serverError is not null)
            throw Failure(_serverError);

        base.Render(writer);

        if (_outletScript is not null)
            writer.Write(_outletScript);
    }

    /// <summary>
    /// Writes the component's server-rendered HTML inside the element, where there is any, with the content where the
    /// component placed it; where there is none, the content alone.
    /// </summary>
    /// <param name="writer">The writer to render to.</param>
    protected override void RenderContents(HtmlTextWriter writer)
    {
        if (_serverHtml is null)
        {
            foreach (var content in _contents)
                RenderContent(writer, content);

            return;
        }

        if (_contents.Count == 0)
        {
            writer.Write(_serverHtml);
            return;
        }

        foreach (var (html, content) in Split(_serverHtml))
        {
            writer.Write(html);
            if (content is not null)
                RenderContent(writer, content);
        }
    }

    /// <summary>
    /// The component's HTML in parts, each up to the content that follows it, the last followed by none.
    /// </summary>
    /// <param name="html">The HTML.</param>
    IEnumerable<(string Html, ComponentContent? Content)> Split(string html)
    {
        var at = 0;
        foreach (Match match in Regex.Matches(html, $"<!--node-content:{_contentToken}:([0-9]+)-->"))
        {
            yield return (html.Substring(at, match.Index - at), _contents[int.Parse(match.Groups[1].Value)]);
            at = match.Index + match.Length;
        }

        yield return (html.Substring(at), null);
    }

    /// <summary>
    /// Writes content, in an element of its own.
    /// </summary>
    /// <param name="writer">The writer to render to.</param>
    /// <param name="content">The content.</param>
    void RenderContent(HtmlTextWriter writer, ComponentContent content)
    {
        // Whether the component is around it, the browser learns from the element: the control's script is made before the
        // component renders.
        writer.Write("<div data-node-content=\"" + HttpUtility.HtmlAttributeEncode(ClientID + ":" + content.Key) + "\"" + (_serverHtml is null ? "" : " data-node-rendered=\"\"") + " style=\"display:contents\">");

        // To the page's own writer, not through a string: an UpdatePanel writes itself differently to each.
        if (content.Container is ComponentProp prop)
            prop.RenderContent(writer);
        else
            RenderChildren(writer);

        writer.Write("</div>");
    }

    /// <summary>
    /// Writes a value as a JavaScript literal. The default encoder escapes <c>&lt;</c>, <c>&gt;</c> and <c>&amp;</c>,
    /// so no value can close the script element.
    /// </summary>
    /// <typeparam name="T">The value's type.</typeparam>
    /// <param name="value">The value.</param>
    static string ToScript<T>(T value)
    {
        return JsonSerializer.Serialize(value);
    }

    /// <summary>
    /// A client file's URL: a path from the application's root stamped with the file's write time, so a new build is
    /// not served from a browser's cache, and <see langword="null"/> where the file is not there; any other URL as it
    /// is.
    /// </summary>
    /// <param name="path">The path or URL.</param>
    string? Url(string path)
    {
        if (path.StartsWith("~/", StringComparison.Ordinal) == false)
            return path;

        var file = Context.Server.MapPath(path);
        if (File.Exists(file) == false)
            return null;

        return ResolveUrl(path) + "?v=" + File.GetLastWriteTimeUtc(file).Ticks;
    }

    /// <summary>
    /// The controls on a page whose components one server module renders, in one call.
    /// </summary>
    /// <param name="module">The module.</param>
    sealed class ServerRenderGroup(NodeModuleSource module)
    {

        /// <summary>
        /// The module.
        /// </summary>
        public NodeModuleSource Module { get; } = module;

        /// <summary>
        /// The controls.
        /// </summary>
        public List<Component> Controls { get; } = [];

        /// <summary>
        /// How long the render may take: the longest any of the controls allows.
        /// </summary>
        public TimeSpan Timeout { get; private set; } = TimeSpan.Zero;

        /// <summary>
        /// Adds a control.
        /// </summary>
        /// <param name="control">The control.</param>
        public void Add(Component control)
        {
            Controls.Add(control);
            if (control.ServerRenderTimeout > Timeout)
                Timeout = control.ServerRenderTimeout;
        }

    }

    /// <summary>
    /// What a command's callback posts back.
    /// </summary>
    sealed class PostedCommand
    {

        /// <summary>
        /// The command's name.
        /// </summary>
        public string? Name { get; set; }

        /// <summary>
        /// What the component called the callback with.
        /// </summary>
        public JsonElement[]? Args { get; set; }

    }

}
