# Alethic.Node.AspNet.Components

JavaScript components on ASP.NET Web Forms pages, through a `Component` control: props from markup or code, kept in
view state; callbacks as server commands, posting back partially in an `UpdatePanel`; rendered on the server first,
on Node.js embedded in the worker process ([Alethic.Node.AspNet](https://www.nuget.org/packages/Alethic.Node.AspNet)).
React or any framework.

```shell
dotnet add package Alethic.Node.AspNet.Components
dotnet add package Microsoft.JavaScript.LibNode.win-x64
```

LibNode 26 is 64-bit only: the site runs in a 64-bit application pool.

## Setup

Register the prefix in `web.config`, and give every control your client's two modules with a skin, as a style sheet
theme so a page's own values win:

```xml
<pages styleSheetTheme="Site">
    <controls>
        <add tagPrefix="node" namespace="Alethic.Node.AspNet.Components" assembly="Alethic.Node.AspNet.Components" />
    </controls>
</pages>
```

```aspx
<%-- App_Themes/Site/Component.skin --%>
<%@ Register Assembly="Alethic.Node.AspNet.Components" Namespace="Alethic.Node.AspNet.Components" TagPrefix="node" %>
<node:Component runat="server" Module="~/client/client.js" ServerModule="~/App_Data/client/server.cjs" />
```

## On a page

```aspx
<node:Component ID="rcPanel" runat="server" Name="GreetingPanel" OnCommand="rcPanel_Command">
    <node:ComponentProp Name="title" Value="Hello" />
    <node:ComponentProp Name="limit" Value="5" Type="Number" />
    <node:ComponentProp Name="filter">
        <node:ComponentProp Name="brand" Value="Eppendorf" />
    </node:ComponentProp>
    <node:ComponentCallback Name="onGreeted" CommandName="Greeted" />
</node:Component>
```

```csharp
rcPanel.Props["title"] = "Pipettes";                        // kept in view state

protected void rcPanel_Command(object sender, ComponentCommandEventArgs e)
{
    if (e.CommandName == "Greeted")
        e.Result = SaveAsync(e.Argument<string>(0));         // what the callback's promise resolves to
}
```

`Name` is the name your client knows the component by. A prop with named children is an object, with unnamed
ones an array; `Value='<%# … %>'` binds. A callback is a function returning a promise; calling it raises `Command`,
which bubbles as a button's does. A `Task` result needs `Async="true"`. `OnClientCommand` names a script function
that sees the command first and may return `false` to keep it in the browser.

| Property | |
| --- | --- |
| `Module` | The browser's ES module. Unset, the page's global scope. |
| `ServerModule` | The server's module, CommonJS or ES. Unset, no server render. |
| `ServerRender`, `ServerRenderTimeout` | `true`; 10 s. |

A component that fails on the server throws a `ComponentRenderException` from its control, unless it was given content
(below); a render that fails as a whole fails the page.

## Web Forms content in a prop

A prop with markup or controls in it is content of the page:

```aspx
<node:Component ID="rcShell" runat="server" Name="Shell">
    <node:ComponentProp Name="title" Value="Orders" />
    <node:ComponentProp Name="toolbar">
        <asp:TextBox ID="Find" runat="server" />
        <asp:Button ID="Search" runat="server" Text="Search" OnClick="Search_Click" />
    </node:ComponentProp>
    <node:ComponentProp Name="children">
        <asp:ContentPlaceHolder ID="Main" runat="server" />
    </node:ComponentProp>
</node:Component>
```

Content is always in a prop, and the page names it: `children` here is what React calls what is between a component's
tags, and nothing to the package. The component says where each goes, and Web Forms renders it there. Controls keep their ids, view state, events and
validators, post back as they would without the component around them, and are never touched in the browser. There may
be an `UpdatePanel` among them, other components, or the form itself. A component shows each piece once, and keeps it on
the page, hidden or not: its fields have to be there to post back.

The content is shown whatever becomes of the component:

- Without a server render, it is sent by itself, and the component appears around it in the browser.
- A component that throws on the server, or does not place its content exactly once, does not fail the page: the
  content is sent by itself, and the control raises `ServerRenderFailed` with the exception, for the page to log, or to
  throw. What stops the server render as a whole, such as its timeout, still fails the page.
- Content the component takes off the page in the browser is put back at the end of the control's element.

## The modules

Each build exports one function, which is given the control's `Name` as it is written and finds the component itself.
What names mean, and how components render, is yours: these use React, and take a name for an export, or a dotted path
through one, such as `Catalog.ProductCard`. Both modules share the lookup:

```ts
export function findComponent(components, name) {
    const component = name.split(".").reduce((at, key) => at?.[key], components);
    if (component == null) throw new Error(`There is no component ${name}.`);
    return component;
}
```

**Browser: `outlet(name, element, props)`** places the component in the element, which holds the server's HTML,
and returns a remover, or `{ remove(), update(element, props) }`. With `update`, a partial postback that renders the
control again hands the component its new element and props, and its state lives on.

```tsx
import * as components from "./components";

export function outlet(name, element, props) {
    const Component = findComponent(components, name);
    const container = document.createElement("div");
    element.replaceChildren(container);
    const root = createRoot(container);
    root.render(<Component {...props} />);
    return {
        remove: () => root.unmount(),
        update(next, props) { next.replaceChildren(container); root.render(<Component {...props} />); },
    };
}
```

**Server: `render(name, props, state)`** returns the component's HTML or throws. `state` is one object shared by
the page's components, for a cache. A `fetch` of the site is answered in process, as the visitor.

```tsx
export async function render(name, props, state) {
    const Component = findComponent(components, name);
    let failure;
    const { prelude } = await prerender(<Component {...props} />, { onError: e => { failure ??= e; } });
    if (failure !== undefined) throw failure;
    return await new Response(prelude).text();
}
```

**Content in the props** is an object marked with `Symbol.for("alethic.node.content")`, for the module to turn into
whatever its framework renders:

- For `render`, `{ html }`: HTML that stands for the content, to write unescaped where the content goes.
- For `outlet` and `update`, `{ element, rendered }`: the element the content is in, and whether the server's HTML of the
  component is around it. If so, leave it where it is, since moving it reloads its frames and loses the focus; if not,
  put it where the component shows it.

A component around content is placed before those in the content. With React, content becomes an element whose HTML React
sets on the server, and skips when it hydrates:

```tsx
const isContent = value => value?.[Symbol.for("alethic.node.content")] === true;

const Content = memo(({ html = "", element }) => {
    const ref = useRef(null);
    useLayoutEffect(() => { if (element.parentNode !== ref.current) ref.current.replaceChildren(element); }, [element]);
    return <div ref={ref} suppressHydrationWarning dangerouslySetInnerHTML={{ __html: html }} />;
});

// In both modules, before rendering <Component {...props} />:
props = Object.fromEntries(Object.entries(props).map(([k, v]) => [k, isContent(v) ? <Content {...v} /> : v]));
```

With content, `render` returns its HTML inside a `<div>`, which `outlet` hydrates, or renders into a new one where
`rendered` is false, with an error boundary that shows the content without the component. For components in the content to
share its context, render them as portals beside `Content`'s element. On the server they render apart, and share only
`state`. The [sample client](https://github.com/alethic/Alethic.Node/blob/main/samples/Sample.Client/src/systemweb/outlets.tsx)
does all of this, and `update`.
