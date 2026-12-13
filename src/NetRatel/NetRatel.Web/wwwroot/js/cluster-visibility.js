export function subscribe(component) {
    const hidden = () => document.visibilityState === "hidden";
    const dispose = () => document.removeEventListener("visibilitychange", changed);
    const changed = () => component.invokeMethodAsync("OnVisibilityChanged", hidden()).catch(dispose);
    document.addEventListener("visibilitychange", changed);
    return { hidden, dispose };
}
