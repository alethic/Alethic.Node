import { useFrame } from "./Frame";

/** Shows and changes the count of the frame whose content it is in, from a control of its own. */
export function FrameNote() {
    const frame = useFrame();

    return (
        <div className="card">
            <p>{frame === null ? "Not in a frame." : <>In a frame that counts <strong>{frame.count}</strong>.</>}</p>
            <button type="button" onClick={frame?.add}>Count from inside</button>
        </div>
    );
}
