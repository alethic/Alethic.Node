import { prerender } from "react-dom/static";
import * as components from "../components";
import { Providers } from "../providers";
import { replaceContent } from "./content";
import { ContentHost } from "./ContentHost";
import { findComponent } from "./findComponent";

/**
 * The server module: `render`, over the same components as the browser entry.
 */

/**
 * Renders one component to HTML, or throws. The library calls it for each component on a page, one
 * after another, with the same `state` object, and does the rest: the callbacks, waiting for their
 * answers, and reporting what failed.
 * @param name the component's name, as the page gives it
 * @param props its props, content of the page among them as the HTML that stands for it
 * @param state the page render's own object, shared by its components
 */
export async function render(name: string, props: object, state: { cache?: Map<string, Promise<unknown>> }) {
    const Component = findComponent(components, name);

    // One cache for the page, as in the browser's one tree, so its components ask once.
    state.cache ??= new Map();

    let surrounds = false;
    const given = replaceContent<{ html: string }>(props, ({ html }, path) => {
        surrounds = true;
        return <ContentHost key={path} html={html} />;
    }) as object;

    // What React recovers from by leaving the component to the browser, it tells only onError: that is still a failure.
    let failure: unknown;
    const { prelude } = await prerender(
        <Providers cache={state.cache}>
            <Component {...given} />
        </Providers>,
        {
            onError: (e, info) => {
                failure ??= e instanceof Error ? Object.assign(e, { componentStack: info?.componentStack }) : e;
            },
        });

    if (failure !== undefined) {
        throw failure;
    }

    const html = await new Response(prelude).text();

    // A component around content is hydrated, in a box of its own that can move to another element.
    return surrounds ? `<div style="display:contents">${html}</div>` : html;
}
