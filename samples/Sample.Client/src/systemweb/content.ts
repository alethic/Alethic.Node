/** What marks content of the page in a component's props. No data can have it, since JSON has no symbols. */
const contentKey = Symbol.for("alethic.node.content");

/**
 * A component's props with each piece of the page's content, however deep, replaced: by what React can render.
 * @param value the props, or a value in them
 * @param replace makes what takes a content's place, from it and its path in the props
 * @param path where the value is
 */
export function replaceContent<T>(value: unknown, replace: (content: T, path: string) => unknown, path = ""): unknown {
    if (Array.isArray(value)) {
        return value.map((item, i) => replaceContent(item, replace, `${path}.${i}`));
    }

    if (value === null || typeof value !== "object") {
        return value;
    }

    return contentKey in value
        ? replace(value as T, path)
        : Object.fromEntries(Object.entries(value).map(([key, item]) => [key, replaceContent(item, replace, `${path}.${key}`)]));
}
