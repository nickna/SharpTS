// An observer can retain or replace the actual Promise on each trip.
import { bench } from "../scripts/lib/bench.ts";

const one = Promise.resolve(1);
const two = Promise.resolve(1);
class Holder {
    p: Promise<number> = one;
    read() { return this.p; }
}
const h = new Holder();
let saved: Promise<number>[] = [];
const reused: Promise<number>[] = [];
let matches = 0;
let last = two;

function observe(value: Promise<number>) {
    last = value;
    if (value === one) matches++;
}

function advance(value: Promise<number>) {
    if (value === one) {
        matches++;
        h.p = two;
    } else {
        h.p = one;
    }
}

function observedRead(n: number) {
    matches = 0;
    h.p = one;
    for (let i = 0; i < n; i++) observe(h.p);
    return matches;
}

function observedMethod(n: number) {
    matches = 0;
    h.p = one;
    for (let i = 0; i < n; i++) observe(h.read());
    return matches;
}

function observedReplace(n: number) {
    matches = 0;
    for (let i = 0; i < n; i++) {
        h.p = (i & 1) === 0 ? two : one;
        observe(h.p);
    }
    return matches;
}

function changingRead(n: number) {
    matches = 0;
    h.p = one;
    for (let i = 0; i < n; i++) advance(h.p);
    return matches;
}

function publish(n: number) {
    const out: Promise<number>[] = [];
    for (let i = 0; i < n; i++) out[i] = h.p;
    saved = out;
    return out.length;
}

function publishChanges(n: number) {
    const out: Promise<number>[] = [];
    for (let i = 0; i < n; i++) {
        h.p = (i & 1) === 0 ? two : one;
        out[i] = h.p;
    }
    saved = out;
    return out.length;
}

function snapshot(n: number) {
    for (let i = 0; i < n; i++) reused[i] = h.p;
    return reused.length;
}

function snapshotChanges(n: number) {
    for (let i = 0; i < n; i++) {
        h.p = (i & 1) === 0 ? two : one;
        reused[i] = h.p;
    }
    return reused.length;
}

function check(values: Promise<number>[], alternating: boolean) {
    for (let i = 0; i < values.length; i++) {
        const expected = alternating && (i & 1) === 0 ? two : one;
        if (values[i] !== expected) throw new Error("wrong reference");
    }
}

function main() {
    const n = 100;
    bench("observe-read", n, () => observedRead(n), n);
    bench("observe-method", n, () => observedMethod(n), n);
    bench("observe-replace", n, () => observedReplace(n), n / 2);
    if (last !== one || h.p !== one) throw new Error("wrong observation");
    bench("observer-changes-field", n, () => changingRead(n), n / 2);
    if (h.p !== one) throw new Error("wrong final reference");
    bench("publish-reads", n, () => publish(n), n);
    check(saved, false);
    bench("publish-replacements", n, () => publishChanges(n), n);
    check(saved, true);
    bench("reuse-reads", n, () => snapshot(n), n);
    check(reused, false);
    bench("reuse-replacements", n, () => snapshotChanges(n), n);
    check(reused, true);
}
main();
