// Publish the arrays and objects so the intermediate identities escape.
import { bench } from "../scripts/lib/bench.ts";

const ready = Promise.resolve(42);
const pending = new Promise<number>(() => {});
const n = 100;
const arrays: Promise<number>[][] = [];
const records: { v: Promise<number> }[] = [];

bench("array-ready", n, () => {
    for (let i = 0; i < n; i++) arrays[i] = [ready, ready];
    let count = 0;
    for (let i = 0; i < n; i++)
        if (arrays[i][0] === arrays[i][1]) count++;
    return count;
}, n);

bench("array-pending", n, () => {
    for (let i = 0; i < n; i++) arrays[i] = [pending, pending];
    let count = 0;
    for (let i = 0; i < n; i++)
        if (arrays[i][0] === arrays[i][1]) count++;
    return count;
}, n);

bench("array-fresh", n, () => {
    for (let i = 0; i < n; i++) arrays[i] = [Promise.resolve(i), Promise.resolve(i)];
    let count = 0;
    for (let i = 0; i < n; i++)
        if (arrays[i][0] !== arrays[i][1]) count++;
    return count;
}, n);

bench("object-ready", n, () => {
    for (let i = 0; i < n; i++) records[i] = { v: ready };
    let count = 0;
    for (let i = 0; i < n; i++)
        if (records[i].v === ready) count++;
    return count;
}, n);

bench("object-pending", n, () => {
    for (let i = 0; i < n; i++) records[i] = { v: pending };
    let count = 0;
    for (let i = 0; i < n; i++)
        if (records[i].v === pending) count++;
    return count;
}, n);

bench("object-fresh", n, () => {
    for (let i = 0; i < n; i++) records[i] = { v: Promise.resolve(i) };
    let count = 0;
    for (let i = 0; i < n; i++)
        if (records[i].v !== ready && (i === 0 || records[i].v !== records[i - 1].v)) count++;
    return count;
}, n);
