import { createContext, ReactNode, useContext, useState } from "react";

/** What a frame shares with the components in its content. */
const FrameContext = createContext<{ count: number; add: () => void } | null>(null);

/** The frame a component is in, or null: as on the server, where each component renders by itself. */
export function useFrame() {
    return useContext(FrameContext);
}

/**
 * Surrounds the page's own content, which it places as it would any children and any element in its props, with a
 * count of its own that the components in the content share. Its mode makes it fail, so the page shows what becomes of the content:
 *
 * - `server`: it throws on the server alone.
 * - `browser`: it throws in the browser, when it is counted.
 * - `omit`: it does not place its content.
 */
export function Frame({ title, toolbar, mode, onReport, children }: { title: string; toolbar?: ReactNode; mode?: string; onReport?: (count: number) => Promise<string>; children: ReactNode }) {
    const [count, setCount] = useState(0);
    const [reply, setReply] = useState<string | null>(null);

    if (mode === "server" && typeof document === "undefined") {
        throw new Error("The frame threw on the server.");
    }

    if (mode === "browser" && count > 0) {
        throw new Error("The frame threw in the browser.");
    }

    return (
        <FrameContext value={{ count, add: () => setCount(c => c + 1) }}>
            <section className="frame">
                <p><strong>{title}</strong>: this frame counts <strong>{count}</strong>.</p>
                <button type="button" onClick={() => setCount(c => c + 1)}>Count in the frame</button>
                {onReport && (
                    <button type="button" onClick={async () => setReply(await onReport(count))}>Report to the page</button>
                )}
                {toolbar}
                {reply !== null && <p className="reply">{reply}</p>}
                {mode !== "omit" && <div className="frame-content">{children}</div>}
                <p className="note">The end of the frame.</p>
            </section>
        </FrameContext>
    );
}
