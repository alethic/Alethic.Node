import { Ref } from "react";

/**
 * The element the page's content is in, inside the component that surrounds it. React renders what is in it once, on
 * the server, and never looks inside: hydration takes whatever is there, and a later render has nothing to change.
 * @param props
 */
export function ContentHost({ html, ref }: { html: string; ref?: Ref<HTMLDivElement> }) {
    return <div ref={ref} style={{ display: "contents" }} suppressHydrationWarning dangerouslySetInnerHTML={{ __html: html }} />;
}
