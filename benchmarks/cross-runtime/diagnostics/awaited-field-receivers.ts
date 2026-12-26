// Read one live Promise field per iteration. Each timing is for 100 awaits.
// Node needs --experimental-transform-types for the constructor parameter property.
import { benchAsync } from "../scripts/lib/bench.ts";

const ready = Promise.resolve(1);
class Holder {
    p: Promise<number> = ready;
    read() { return this.p; }
    async sum(n: number) {
        let count = 0;
        for (let i = 0; i < n; i++) count += await this.p;
        return count;
    }
}
class Job {
    p: Promise<number>;
    constructor(p: Promise<number>) { this.p = p; }
}
class Bag {
    constructor(public p: Promise<number>) {}
}

const h = new Holder();
const exposed = [h];
let current = h;
const job = new Job(ready);
const bag = new Bag(ready);

async function escaped(n: number) {
    let count = 0;
    for (let i = 0; i < n; i++) count += await h.p;
    return count;
}

async function mutable(n: number) {
    let count = 0;
    for (let i = 0; i < n; i++) count += await current.p;
    return count;
}

async function argument(obj: Holder, n: number) {
    let count = 0;
    for (let i = 0; i < n; i++) count += await obj.p;
    return count;
}

async function assigned(n: number) {
    let count = 0;
    for (let i = 0; i < n; i++) count += await job.p;
    return count;
}

async function parameterProperty(n: number) {
    let count = 0;
    for (let i = 0; i < n; i++) count += await bag.p;
    return count;
}

async function main() {
    const n = 100;
    current = exposed[0];
    if (current.read() !== ready || job.p !== ready || bag.p !== ready) throw new Error("identity");
    await benchAsync("escaped", n, () => escaped(n), n);
    await benchAsync("mutable", n, () => mutable(n), n);
    await benchAsync("argument", n, () => argument(h, n), n);
    await benchAsync("assigned", n, () => assigned(n), n);
    await benchAsync("parameter-property", n, () => parameterProperty(n), n);
    await benchAsync("method", n, () => h.sum(n), n);
}

main();
