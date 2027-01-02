using System.Collections.Generic;
using System.Text.RegularExpressions;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Alethic.Node.AspNet.Components.Tests;

/// <summary>
/// A component around content of the page, on pages of a real site: where the content goes, what becomes of it where the
/// component fails, and that it stays Web Forms'.
/// </summary>
[TestClass]
public class ComponentContentTests
{

    /// <summary>
    /// The server module: a shell around its content, which fails in the way it is told to.
    /// </summary>
    const string ServerModule = """
        const key = Symbol.for('alethic.node.content');
        const html = prop => prop?.[key] === true ? prop.html : `${typeof prop}`;

        const components = {
            Shell(props) {
                const content = props.children;
                switch (props.mode) {
                    case 'throw': throw new Error('shell failed');
                    case 'omit': return '<section></section>';
                    case 'twice': return content.html + content.html;
                    default: return `<section title="${props.title}">[${content.html}]</section>`;
                }
            },
            Leaf: props => `<i>leaf of ${Object.keys(props)}</i>`,
            Parts: props => `<header>${html(props.toolbar)}</header><nav>${html(props.slots?.left)}</nav><main>${html(props.children)}</main><ul>${props.data}</ul>`,
        };

        module.exports = { render: async (name, props) => components[name](props) };
        """;

    /// <summary>
    /// A page whose component surrounds a form's controls, an <c>UpdatePanel</c> and another component.
    /// </summary>
    const string Page = """
        <%@ Page Language="C#" %>
        <script runat="server">
            protected void Page_Load(object sender, EventArgs e)
            {
                Shell.Props["mode"] = Request.QueryString["mode"] ?? "";
                Shell.ServerRender = Request.QueryString["render"] != "off";
                if (Request.QueryString["strict"] != null)
                    Shell.ServerRenderFailed += (s, a) => { throw a.Exception; };
            }

            protected void Shell_Failed(object sender, Alethic.Node.AspNet.Components.ComponentRenderFailedEventArgs e) { Failed.Text = e.Exception.Message; }
            protected void Shell_Command(object sender, Alethic.Node.AspNet.Components.ComponentCommandEventArgs e) { e.Result = "heard"; }
            protected void Save_Click(object sender, EventArgs e) { Saved.Text += IsValid ? "saved " + Who.Text + ";" : "invalid;"; }
            protected void Refresh_Click(object sender, EventArgs e) { Refreshed.Text += "refreshed;"; }
        </script>
        <html><head runat="server"><title>Test</title></head><body><form id="form" runat="server">
            <asp:ScriptManager ID="Scripts" runat="server" />
            <asp:Literal ID="Failed" runat="server" />
            <node:Component ID="Shell" runat="server" Name="Shell" ServerModule="~/server.cjs" OnCommand="Shell_Command" OnServerRenderFailed="Shell_Failed">
                <node:ComponentProp Name="title" Value="A &lt; B" />
                <node:ComponentCallback Name="onGo" CommandName="Go" />
                <node:ComponentProp Name="children">
                <p>markup</p>
                <asp:TextBox ID="Who" runat="server" />
                <asp:RequiredFieldValidator ID="Required" runat="server" ControlToValidate="Who" ErrorMessage="needed" />
                <asp:Button ID="Save" runat="server" Text="Save" OnClick="Save_Click" />
                <asp:Literal ID="Saved" runat="server" />
                <asp:UpdatePanel ID="Panel" runat="server">
                    <ContentTemplate>
                        <asp:Literal ID="Refreshed" runat="server" />
                        <asp:Button ID="Refresh" runat="server" CausesValidation="false" OnClick="Refresh_Click" />
                        <node:Component ID="Inner" runat="server" Name="Shell" ServerModule="~/server.cjs"><node:ComponentProp Name="children"><b>inner</b></node:ComponentProp></node:Component>
                    </ContentTemplate>
                </asp:UpdatePanel>
                <node:Component ID="Leaf" runat="server" Name="Leaf" ServerModule="~/server.cjs">
                    <node:ComponentProp Name="a" Value="b" />
                </node:Component>
                </node:ComponentProp>
            </node:Component>
        </form></body></html>
        """;

    static TestSite site = null!;

    /// <summary>
    /// Starts the site.
    /// </summary>
    /// <param name="context">The test context.</param>
    [ClassInitialize]
    public static void Initialize(TestContext context)
    {
        site = new TestSite(new Dictionary<string, string>
        {
            ["server.cjs"] = ServerModule,
            ["Page.aspx"] = Page,
            ["Async.aspx"] = Page.Replace("Language=\"C#\"", "Language=\"C#\" Async=\"true\""),
            ["Code.aspx"] = """
                <%@ Page Language="C#" %>
                <node:Component ID="Shell" runat="server" Name="Shell" ServerModule="~/server.cjs"><node:ComponentProp Name="children"><% for (var i = 0; i < 3; i++) { %><%= i %>,<% } %></node:ComponentProp></node:Component>
                """,
            ["Parts.aspx"] = """
                <%@ Page Language="C#" %>
                <script runat="server">
                    protected void Page_Load(object sender, EventArgs e)
                    {
                        Shell.Props["data"] = Alethic.Node.AspNet.Components.ComponentValue.FromObject(new System.Collections.Generic.Dictionary<string, string> { { "$componentContent", "toolbar" } });
                        if (!IsPostBack && Request.QueryString["remove"] != null)
                            Shell.Props.Remove("toolbar");
                        Hidden.Visible = Request.QueryString["hide"] == null;
                    }

                    protected void Go_Click(object sender, EventArgs e) { Done.Text += "went to " + Find.Text + ";"; }
                </script>
                <html><head runat="server"></head><body><form id="form" runat="server">
                    <node:Component ID="Shell" runat="server" Name="Parts" ServerModule="~/server.cjs">
                        <node:ComponentProp Name="toolbar">
                            <asp:TextBox ID="Find" runat="server" /><asp:Button ID="Go" runat="server" Text="Go" OnClick="Go_Click" /><asp:Literal ID="Done" runat="server" />
                            <node:Component ID="Leaf" runat="server" Name="Leaf" ServerModule="~/server.cjs" />
                        </node:ComponentProp>
                        <node:ComponentProp Name="slots">
                            <!-- Nested as any prop is. -->
                            <node:ComponentProp ID="Hidden" Name="left"><% for (var i = 0; i < 3; i++) { %><%= i %>,<% } %></node:ComponentProp>
                        </node:ComponentProp>
                        <node:ComponentProp Name="children"><b>main</b></node:ComponentProp>
                    </node:Component>
                </form></body></html>
                """,
            ["Unnamed.aspx"] = """
                <%@ Page Language="C#" %>
                <node:Component ID="Shell" runat="server" Name="Shell" ServerModule="~/server.cjs"><b>in no prop</b></node:Component>
                """,
            ["Site.Master"] = """
                <%@ Master Language="C#" %>
                <html><head runat="server"></head><body>
                    <node:Component ID="Shell" runat="server" Name="Shell" ServerModule="~/server.cjs">
                        <node:ComponentProp Name="children"><form id="form" runat="server"><asp:ContentPlaceHolder ID="Main" runat="server" /></form></node:ComponentProp>
                    </node:Component>
                </body></html>
                """,
            ["Mastered.aspx"] = """
                <%@ Page Language="C#" MasterPageFile="~/Site.Master" %>
                <asp:Content ContentPlaceHolderID="Main" runat="server"><asp:TextBox ID="Who" runat="server" /></asp:Content>
                """,
        });
    }

    /// <summary>
    /// Stops the site.
    /// </summary>
    [ClassCleanup]
    public static void Cleanup()
    {
        site.Dispose();
    }

    /// <summary>
    /// Asks for a page, which answers well, and takes the whitespace between its tags out.
    /// </summary>
    static string Get(string page)
    {
        var response = site.Get(page);
        Assert.AreEqual(200, response.Status, response.Body);
        return Flat(response.Body);
    }

    /// <summary>
    /// HTML without the whitespace around its tags.
    /// </summary>
    static string Flat(string html) => Regex.Replace(html, @"\s*(<|>)\s*", "$1");

    /// <summary>
    /// The content is where the component placed it, in an element of its own, with its controls' ids as they would be
    /// anywhere, and the props are not in it.
    /// </summary>
    /// <param name="page">The page, asynchronous or not.</param>
    [TestMethod]
    [DataRow("Page.aspx")]
    [DataRow("Async.aspx")]
    public void Content_is_rendered_where_the_component_places_it(string page)
    {
        var html = Get(page);

        StringAssert.Contains(html, """<div id="Shell"><section title="A < B">[<div data-node-content="Shell:children" data-node-rendered="" style="display:contents"><p>markup</p><input name="Who" type="text" id="Who" />""".Replace(" < ", "<"));
        StringAssert.Contains(html, """<div data-node-content="Inner:children" data-node-rendered="" style="display:contents"><b>inner</b></div>]</section>""");
        StringAssert.Contains(html, "<i>leaf of a</i></div></div>]</section></div>");
        Assert.DoesNotContain("node-content:", html);
    }

    /// <summary>
    /// The browser is told which controls have content, and which are in it; a control without content is told neither.
    /// </summary>
    [TestMethod]
    public void The_script_says_what_has_content_and_what_is_in_it()
    {
        var html = Get("Page.aspx");

        StringAssert.Contains(html, "\"title\":\"A \\u003C B\",\"onGo\":{\"$componentCommand\":\"Go\"},\"children\":{\"$componentContent\":\"children\"},\"mode\":\"\"},\"content\":[\"children\"]});");
        StringAssert.Contains(html, "\"props\":{\"children\":{\"$componentContent\":\"children\"}},\"content\":[\"children\"],\"within\":\"Shell\",\"panel\":\"Panel\"});");
        StringAssert.Contains(html, "\"props\":{\"a\":\"b\"},\"within\":\"Shell\"});");
    }

    /// <summary>
    /// A control with content is not registered to post back partially, which would make every control in the content do
    /// so; one without is.
    /// </summary>
    [TestMethod]
    public void A_control_with_content_leaves_its_contents_postbacks_alone()
    {
        var registered = Regex.Match(site.Get("Page.aspx").Body, @"_initialize\([^;]*;").Value;

        StringAssert.Contains(registered, "'Leaf'");
        Assert.DoesNotContain("'Shell'", registered);
        Assert.DoesNotContain("'Inner'", registered);
    }

    /// <summary>
    /// Code blocks are content too, although the page has no controls for them.
    /// </summary>
    [TestMethod]
    public void Code_blocks_are_content()
    {
        StringAssert.Contains(Get("Code.aspx"), """style="display:contents">0,1,2,</div>]</section>""");
    }

    /// <summary>
    /// A component in a master page surrounds the page's form.
    /// </summary>
    [TestMethod]
    public void A_master_pages_component_surrounds_the_page()
    {
        StringAssert.Matches(Get("Mastered.aspx"), new Regex("""style="display:contents"><form .*<input name="ctl00\$Main\$Who" type="text" id="Main_Who" />.*</form></div>\]</section></div>""", RegexOptions.Singleline));
    }

    /// <summary>
    /// Where the component does not render on the server, the content is sent by itself.
    /// </summary>
    [TestMethod]
    public void Content_is_sent_without_a_server_render()
    {
        StringAssert.Contains(Get("Page.aspx?render=off"), """<div id="Shell"><div data-node-content="Shell:children" style="display:contents"><p>markup</p>""");
    }

    /// <summary>
    /// A component that throws, or does not place its content once, leaves the content to be sent by itself, and the page
    /// hears why.
    /// </summary>
    /// <param name="mode">How it fails.</param>
    /// <param name="message">What the page hears.</param>
    [TestMethod]
    [DataRow("throw", "shell failed")]
    [DataRow("omit", "It did not place its content 'children'.")]
    [DataRow("twice", "It placed its content 'children' 2 times.")]
    public void A_component_that_fails_leaves_its_content(string mode, string message)
    {
        var html = Get("Page.aspx?mode=" + mode);

        StringAssert.Contains(html, $"The component Shell of 'Shell' failed to render on the server: {message}");
        StringAssert.Contains(html, """<div id="Shell"><div data-node-content="Shell:children" style="display:contents"><p>markup</p>""");
    }

    /// <summary>
    /// Each prop that is content goes where the component places it, whatever order that is in, and however deep the prop
    /// is; data that looks like one is data.
    /// </summary>
    [TestMethod]
    public void Props_can_be_content()
    {
        var html = Get("Parts.aspx");

        StringAssert.Contains(html, """<header><div data-node-content="Shell:toolbar" data-node-rendered="" style="display:contents"><input name="Find" type="text" id="Find" />""");
        StringAssert.Contains(html, """<nav><div data-node-content="Shell:slots.left" data-node-rendered="" style="display:contents">0,1,2,</div></nav>""");
        StringAssert.Contains(html, """<main><div data-node-content="Shell:children" data-node-rendered="" style="display:contents"><b>main</b></div></main><ul>[object Object]</ul>""");
        StringAssert.Contains(html, "\"content\":[\"toolbar\",\"slots.left\",\"children\"]");
        StringAssert.Contains(html, "\"props\":{},\"within\":\"Shell\"");
    }

    /// <summary>
    /// Content needs a prop, whose name the component is given it by.
    /// </summary>
    [TestMethod]
    public void Content_in_no_prop_fails()
    {
        var response = site.Get("Unnamed.aspx");

        Assert.AreEqual(500, response.Status);
        StringAssert.Contains(response.Body, "has content that is in no prop. Put it in a ComponentProp");
    }

    /// <summary>
    /// The controls in a prop post back, and keep their view state, and so do props code changed beside them.
    /// </summary>
    [TestMethod]
    public void Content_in_a_prop_posts_back()
    {
        var first = site.Post("Parts.aspx", site.Get("Parts.aspx"), false, ("Find", "a"), ("Go", "Go"));
        var second = site.Post("Parts.aspx", first, false, ("Find", "b"), ("Go", "Go"));

        Assert.AreEqual(200, second.Status, second.Body);
        StringAssert.Contains(second.Body, "went to a;went to b;");
        StringAssert.Contains(second.Body, "data-node-content=\"Shell:toolbar\" data-node-rendered");
    }

    /// <summary>
    /// Content code takes out of the props is not on the page, nor are the components in it, on a postback either.
    /// </summary>
    [TestMethod]
    public void Content_taken_out_of_the_props_is_not_rendered()
    {
        var response = site.Get("Parts.aspx?remove=1");
        foreach (var body in new[] { response.Body, site.Post("Parts.aspx?remove=1", response, false).Body })
        {
            StringAssert.Contains(body, "<header>undefined</header>");
            Assert.DoesNotContain("id=\"Find\"", body);
            Assert.DoesNotContain("\"id\":\"Leaf\"", body);
        }
    }

    /// <summary>
    /// Content whose prop is not visible is empty.
    /// </summary>
    [TestMethod]
    public void Content_that_is_not_visible_is_empty()
    {
        StringAssert.Contains(Get("Parts.aspx?hide=1"), """<nav><div data-node-content="Shell:slots.left" data-node-rendered="" style="display:contents"></div></nav>""");
    }

    /// <summary>
    /// A handler of the failure fails the page by throwing it.
    /// </summary>
    [TestMethod]
    public void A_handler_can_fail_the_page()
    {
        var response = site.Get("Page.aspx?mode=throw&strict=1");

        Assert.AreEqual(500, response.Status);
        StringAssert.Contains(response.Body, "shell failed");
    }

    /// <summary>
    /// A full postback reaches the controls in the content, with their values, validators and view state.
    /// </summary>
    [TestMethod]
    public void Content_posts_back()
    {
        var first = site.Post("Page.aspx", site.Get("Page.aspx"), false, ("Who", "Ada"), ("Save", "Save"));
        StringAssert.Contains(first.Body, "saved Ada;");

        var second = site.Post("Page.aspx", first, false, ("Who", ""), ("Save", "Save"));
        StringAssert.Contains(second.Body, "saved Ada;invalid;");
    }

    /// <summary>
    /// A partial postback sends the panel in the content, and not the component around it.
    /// </summary>
    [TestMethod]
    public void A_panel_in_the_content_updates()
    {
        var page = site.Get("Page.aspx");
        var delta = site.Post("Page.aspx", page, true, ("Scripts", "Panel|Refresh"), ("Who", ""), ("Refresh", ""));

        Assert.AreEqual(200, delta.Status, delta.Body);
        StringAssert.Contains(delta.Body, "|updatePanel|Panel|");
        StringAssert.Contains(delta.Body, "refreshed;");
        StringAssert.Contains(delta.Body, "<b>inner</b>");
        StringAssert.Contains(delta.Body, @"place({\""id\"":\""Inner\""");
        Assert.DoesNotContain("markup", delta.Body);
        Assert.DoesNotContain(@"place({\""id\"":\""Shell\""", delta.Body);
    }

    /// <summary>
    /// The surrounding component's command, posted back partially, is answered.
    /// </summary>
    [TestMethod]
    public void A_surrounding_components_command_is_answered()
    {
        var delta = site.Post("Page.aspx", site.Get("Page.aspx"), true, ("Scripts", "Scripts|Shell"), ("__EVENTTARGET", "Shell"), ("__EVENTARGUMENT", """{"name":"Go","args":[]}"""));

        StringAssert.Contains(delta.Body, "|dataItem|Shell|\"heard\"|");
    }

}
