using System;
using System.IO;
using System.Threading.Tasks;

using Alethic.Node.Tests;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JavaScript.NodeApi;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Alethic.Node.AspNet.Components.Tests;

/// <summary>
/// What <c>Components.js</c> does with a control's content, run on Node against as much of a page as it asks for.
/// </summary>
[TestClass]
public class ComponentsScriptTests
{

    /// <summary>
    /// A page of elements that know their parent, and a <c>run</c> that gives each test a page and a script of its own.
    /// </summary>
    const string Page = """
        class Element {
            constructor(id, attributes = {}, children = []) {
                this.id = id;
                this.attributes = attributes;
                this.children = [];
                this.parentNode = null;
                children.forEach(i => this.appendChild(i));
            }
            get isConnected() { return this.isRoot === true || (this.parentNode?.isConnected ?? false); }
            appendChild(child) { child.remove(); child.parentNode = this; this.children.push(child); changed(); return child; }
            remove() {
                if (this.parentNode !== null) {
                    this.parentNode.children.splice(this.parentNode.children.indexOf(this), 1);
                    this.parentNode = null;
                    changed();
                }
            }
            all() { return this.children.flatMap(i => [i, ...i.all()]); }
            querySelectorAll() { return this.all().filter(i => 'data-node-content' in i.attributes); }
            getAttribute(name) { return this.attributes[name]; }
            hasAttribute(name) { return name in this.attributes; }
        }

        let observer = null;
        let queued = false;
        function changed() {
            if (observer !== null && queued === false) {
                queued = true;
                queueMicrotask(() => { queued = false; observer(); });
            }
        }

        const body = new Element('body');
        body.isRoot = true;

        const control = (id, rendered, ...inside) =>
            new Element(id, {}, [new Element('', { 'data-node-content': `${id}:children`, ...(rendered ? { 'data-node-rendered': '' } : {}) }, inside)]);

        const turn = () => new Promise(resolve => setImmediate(resolve));
        const errors = [];
        const log = [];

        globalThis.window = globalThis;
        globalThis.MutationObserver = class { constructor(f) { observer = f; } observe() { } };
        globalThis.document = {
            readyState: 'complete',
            getElementById: id => body.all().find(i => i.id === id) ?? null,
            addEventListener(name, f) { this.parsed = f; },
        };
        console.error = e => errors.push(String(e));

        // The page's global scope is the module.
        const key = Symbol.for('alethic.node.content');
        const contentOf = props => props.children?.[key] === true ? props.children : undefined;
        globalThis.outlet = (name, element, props) => {
            const content = contentOf(props);
            log.push(`place ${element.id} ${content === undefined ? 'bare' : content.rendered}`);
            if (props.fail) {
                content.element.remove();
                throw new Error('failed');
            }

            return {
                remove: () => log.push(`remove ${element.id}`),
                update: (element, props) => log.push(`update ${element.id} ${contentOf(props)?.element === element.children[0]}`),
            };
        };

        const place = (id, { props, ...more } = {}) => AlethicNodeComponents.place({
            id, target: id, name: 'Shell', ...more,
            props: { ...props, ...(more.content ? { children: { $componentContent: 'children' } } : {}) },
        });
        const inside = id => document.getElementById(id).all().some(i => 'data-node-content' in i.attributes);

        """;

    static NodeEnginePool pool = null!;

    /// <summary>
    /// Starts a pool.
    /// </summary>
    /// <param name="context">The test context.</param>
    [ClassInitialize]
    public static void Initialize(TestContext context)
    {
        pool = new NodeEnginePool(new NodeEnginePoolOptions() { EngineCount = 1 }, NullLoggerFactory.Instance, new NoServices());
    }

    /// <summary>
    /// Stops the pool.
    /// </summary>
    [ClassCleanup]
    public static async Task Cleanup()
    {
        await pool.DisposeAsync();
    }

    /// <summary>
    /// Runs a test's script on a page of its own, with <c>Components.js</c>, and answers with what it returns, as JSON.
    /// </summary>
    /// <param name="script">The script.</param>
    static async Task<string> RunAsync(string script)
    {
        using var stream = typeof(Component).Assembly.GetManifestResourceStream(Component.ScriptResource)!;
        using var reader = new StreamReader(stream);

        // The script does nothing where it finds itself on the page already, as on an engine another test has used.
        var module = TestModules.FromText("page.cjs", Page + "delete globalThis.AlethicNodeComponents;\n" + reader.ReadToEnd() +
            "\nmodule.exports = { async run() {\n" + script + "\n} };");

        return await pool.RunAsync(module, async exports =>
        {
            var result = await ((JSPromise)exports.CallMethod("run")).AsTask();
            return (string)JSValue.Global["JSON"].CallMethod("stringify", result);
        });
    }

    /// <summary>
    /// An outlet is given the control's content and whether the server rendered the component around it; a control
    /// without content gives it none.
    /// </summary>
    [TestMethod]
    public async Task An_outlet_is_given_the_content()
    {
        Assert.AreEqual("""["place a true","place b false","place c bare"]""", await RunAsync("""
            body.appendChild(control('a', true));
            body.appendChild(control('b', false));
            body.appendChild(new Element('c'));
            await place('a', { content: ["children"] });
            await place('b', { content: ["children"] });
            await place('c');
            return log;
            """));
    }

    /// <summary>
    /// Content is found wherever it is in the props, and data that looks like content the control does not have is data.
    /// </summary>
    [TestMethod]
    public async Task Content_is_found_anywhere_in_the_props()
    {
        Assert.AreEqual("""[true,true,"x"]""", await RunAsync("""
            body.appendChild(new Element('a', {}, [new Element('left', { 'data-node-content': 'a:slots.left' })]));
            let got;
            globalThis.outlet = (name, element, props) => { got = props; };
            await AlethicNodeComponents.place({ id: 'a', name: 'Shell', content: ['slots.left'], props: {
                slots: { left: { $componentContent: 'slots.left' } },
                data: { $componentContent: 'x' },
            } });
            return [got.slots.left[key], got.slots.left.element.id === 'left', got.data.$componentContent];
            """));
    }

    /// <summary>
    /// An outlet is given the name as it is written, and what it throws for one is reported with the control it is of.
    /// </summary>
    [TestMethod]
    public async Task An_outlet_is_given_the_name()
    {
        Assert.AreEqual("""["Catalog.Card","The component Catalog.Card of a could not be placed: no such thing","no such thing"]""", await RunAsync("""
            body.appendChild(new Element('a'));
            let given;
            globalThis.outlet = name => {
                given = name;
                throw new Error('no such thing');
            };
            const error = await place('a', { name: 'Catalog.Card' }).catch(e => e);
            return [given, error.message, error.cause.message];
            """));
    }

    /// <summary>
    /// Placed again under another name, the component is another, and not the one there was with new props.
    /// </summary>
    [TestMethod]
    public async Task Another_name_is_another_component()
    {
        Assert.AreEqual("""["place a bare","update a false","remove a","place a bare"]""", await RunAsync("""
            body.appendChild(new Element('a', {}, [new Element('x')]));
            await place('a');
            await place('a');
            await place('a', { name: 'Other' });
            return log;
            """));
    }

    /// <summary>
    /// A control in another's content is placed after it, although its script runs first, and also where the other
    /// fails.
    /// </summary>
    /// <param name="props">The surrounding component's props.</param>
    [TestMethod]
    [DataRow("{}")]
    [DataRow("{ fail: true }")]
    public async Task A_surrounding_component_is_placed_first(string props)
    {
        Assert.AreEqual("""["place outer true","place inner bare"]""", await RunAsync($$"""
            body.appendChild(control('outer', true, new Element('inner')));
            const inner = place('inner', { within: 'outer' });
            await turn();
            await place('outer', { content: ["children"], props: {{props}} }).catch(() => { });
            await inner;
            return log;
            """));
    }

    /// <summary>
    /// A control with content waits for the page to be parsed, since the script may be inside the component.
    /// </summary>
    [TestMethod]
    public async Task A_surrounding_component_waits_for_the_page()
    {
        Assert.AreEqual("""[0,1]""", await RunAsync("""
            body.appendChild(control('a', true));
            document.readyState = 'loading';
            const placed = place('a', { content: ["children"] });
            await turn();
            const before = log.length;
            document.parsed();
            await placed;
            return [before, log.length];
            """));
    }

    /// <summary>
    /// Placed again in new markup, as after a partial postback, the component is updated with the new content, and what is
    /// in the content after it.
    /// </summary>
    [TestMethod]
    public async Task A_partial_postback_updates_with_the_new_content()
    {
        Assert.AreEqual("""["update outer true","update inner false"]""", await RunAsync("""
            body.appendChild(control('outer', true, new Element('inner', {}, [new Element('x')])));
            await place('outer', { content: ["children"] });
            await place('inner', { within: 'outer' });
            log.length = 0;
            document.getElementById('outer').remove();
            body.appendChild(control('outer', true, new Element('inner', {}, [new Element('x')])));
            await turn();
            const outer = place('outer', { content: ["children"] });
            await Promise.all([outer, place('inner', { within: 'outer' })]);
            return log;
            """));
    }

    /// <summary>
    /// Content the component takes off the page is put back in the control's element, and what is in it stays placed.
    /// </summary>
    [TestMethod]
    public async Task Content_taken_off_the_page_is_put_back()
    {
        Assert.AreEqual("""[true,["place outer true","place inner bare"],1]""", await RunAsync("""
            body.appendChild(control('outer', true, new Element('inner')));
            await place('outer', { content: ["children"] });
            await place('inner', { within: 'outer' });
            document.getElementById('outer').children[0].remove();
            await turn();
            return [inside('outer'), log, errors.length];
            """));
    }

    /// <summary>
    /// So is content an outlet had taken when it threw.
    /// </summary>
    [TestMethod]
    public async Task Content_outlives_an_outlet_that_throws()
    {
        Assert.AreEqual("""["The component Shell of a could not be placed: failed",true]""", await RunAsync("""
            body.appendChild(control('a', true));
            const message = await place('a', { content: ["children"], props: { fail: true } }).catch(e => e.message);
            return [message, inside('a')];
            """));
    }

    /// <summary>
    /// The component is removed, and its content with it, when its control leaves the page.
    /// </summary>
    [TestMethod]
    public async Task A_control_that_leaves_takes_its_content()
    {
        Assert.AreEqual("""["place a true","remove a"]""", await RunAsync("""
            body.appendChild(control('a', true));
            await place('a', { content: ["children"] });
            document.getElementById('a').remove();
            await turn();
            return log;
            """));
    }

    /// <summary>
    /// On a page with a <c>ScriptManager</c> a component with content asks for its own partial postback, of the panel it is
    /// in; one without posts back as any control, which the manager makes partial.
    /// </summary>
    [TestMethod]
    public async Task A_command_asks_for_a_partial_postback()
    {
        Assert.AreEqual("""[[["P"],"a","{\"name\":\"Go\",\"args\":[1]}"],[null,"b","{\"name\":\"Go\",\"args\":[1]}"],["c","{\"name\":\"Go\",\"args\":[1]}"]]""", await RunAsync("""
            const posted = [];
            const manager = { add_endRequest() { }, remove_endRequest() { }, beginAsyncPostBack: (...args) => posted.push(args) };
            globalThis.Sys = { WebForms: { PageRequestManager: { getInstance: () => manager } } };
            globalThis.__doPostBack = (...args) => posted.push(args);
            globalThis.outlet = (name, element, props) => { props.onGo(1); };
            const props = { onGo: { $componentCommand: 'Go' } };
            body.appendChild(control('a', true));
            body.appendChild(control('b', true));
            body.appendChild(new Element('c'));
            await place('a', { content: ["children"], panel: 'P', props });
            await place('b', { content: ["children"], props });
            await place('c', { props });
            await new Promise(resolve => setTimeout(resolve, 20));
            delete globalThis.Sys;
            return posted;
            """));
    }

    /// <summary>
    /// A provider of no services.
    /// </summary>
    sealed class NoServices : IServiceProvider
    {

        /// <summary>
        /// Provides nothing.
        /// </summary>
        /// <param name="serviceType">The service asked for.</param>
        public object? GetService(Type serviceType) => null;

    }

}
