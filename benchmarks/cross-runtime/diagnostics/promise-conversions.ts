// Plain Promises with no custom hooks. Include non-Promise controls for
// changes to the shared JSON and template helpers. Keep outside the snapshot.
import { bench } from "../scripts/lib/bench.ts";

const p = Promise.resolve(42);
const q = new Promise<number>(() => {});
const items = [p, q];
const control = { x: 1, y: "ok" };
const n = 100;

bench("json", n, () => {
    let len = 0;
    for (let i = 0; i < n; i++) len += JSON.stringify(p).length;
    return len;
}, n * 2);

bench("json-list", n, () => {
    let len = 0;
    for (let i = 0; i < n; i++) len += JSON.stringify(items).length;
    return len;
}, n * 7);

bench("json-plain", n, () => {
    let len = 0;
    for (let i = 0; i < n; i++) len += JSON.stringify(control).length;
    return len;
}, n * 16);

bench("promise-string", n, () => {
    let len = 0;
    for (let i = 0; i < n; i++) len += String(p).length;
    return len;
}, n * 16);

bench("implicit", n, () => {
    let len = 0;
    for (let i = 0; i < n; i++) len += `${p}`.length;
    return len;
}, n * 16);

bench("concat", n, () => {
    let len = 0;
    for (let i = 0; i < n; i++) len += ("" + p).length;
    return len;
}, n * 16);

bench("plain-template", n, () => {
    let len = 0;
    for (let i = 0; i < n; i++) len += `X${i}`.length;
    return len;
}, 10 * 2 + (n - 10) * 3);
