import { ComponentType } from "react";

/**
 * Finds a component by the name a page gives it: an export, or a dotted path through one, as `Catalog.ProductCard`.
 * @param components what the names are looked up in
 * @param name the control's `Name`
 */
export function findComponent(components: object, name: string): ComponentType<object> {
    const component = name.split(".").reduce<unknown>((at, key) => (at as Record<string, unknown> | null | undefined)?.[key], components);
    if (component === undefined || component === null) {
        throw new Error(`There is no component ${name}.`);
    }

    return component as ComponentType<object>;
}
