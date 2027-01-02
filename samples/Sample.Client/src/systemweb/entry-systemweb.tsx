import { ReactNode } from "react";
import { findComponent } from "./findComponent";
import { createOutlets, PlacedComponent } from "./outlets";
import * as components from "../components";
import { Providers } from "../providers";

/**
 * The browser entry: `outlet`, which places the components a page names.
 */

/** The page's cache: one tree, so one cache. */
const cache = new Map<string, Promise<unknown>>();

const place = createOutlets({
    providers: ({ children }: { children: ReactNode }) => <Providers cache={cache}>{children}</Providers>,
});

/**
 * Places a component on the page.
 * @param name the component's name, as the page gives it
 * @param element the element it appears in
 * @param props its props
 */
export function outlet(name: string, element: Element, props: object): PlacedComponent {
    return place(findComponent(components, name), element, props);
}
