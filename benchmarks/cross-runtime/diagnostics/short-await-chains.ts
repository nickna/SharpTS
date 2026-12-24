// Compare fixed await sites with variable trip counts outside the standard snapshot.
// Use SHARPTS_BENCH_CASE and SHARPTS_BENCH_PARAM to isolate a case and length.
import { benchAsync } from "../scripts/lib/bench.ts";

async function raw(value: number): Promise<number> {
    return await value;
}

async function twice(value: number): Promise<number> {
    const first = await value;
    return await (first + 1);
}

async function resolveTwice(value: number): Promise<number> {
    const first = await Promise.resolve(value);
    const second = await Promise.resolve(first + 1);
    return second + 1;
}

async function fromPromise(input: Promise<number>): Promise<number> {
    return await input;
}

async function fromPromiseTwice(input: Promise<number>): Promise<number> {
    const first = await input;
    return await Promise.resolve(first + 1);
}

async function sumValues(n: number): Promise<number> {
    let sum: number = 0;
    for (let i: number = 0; i < n; i++) sum = sum + await i;
    return sum;
}

async function sumConstants(n: number): Promise<number> {
    let sum: number = 0;
    for (let i: number = 0; i < n; i++) sum = sum + await 7;
    return sum;
}

// Exercise a direct await of a helper inside a loop, without the callback
// dispatch used for the outer benchmark invocation.
async function direct(n: number): Promise<number> {
    let sum = 0;
    for (let i = 0; i < n; i++) sum = sum + await twice(i);
    return sum;
}

async function main(): Promise<void> {
    const value = 13;
    const input = Promise.resolve(value);
    await benchAsync("await-value", 1, () => raw(value), value);
    await benchAsync("await-value", 2, () => twice(value), value + 1);
    await benchAsync("await-resolve", 2, () => resolveTwice(value), value + 2);
    await benchAsync("await-input", 1, () => fromPromise(input), value);
    await benchAsync("await-input", 2, () => fromPromiseTwice(input), value + 1);
    const repetitions = 10;
    await benchAsync("await-direct", repetitions, () => direct(repetitions), repetitions * (repetitions + 1) / 2);
    const sizes: number[] = [0, 1, 2, 10];
    for (let p: number = 0; p < sizes.length; p++) {
        const n = sizes[p];
        await benchAsync("await-index", n, () => sumValues(n), n * (n - 1) / 2);
        await benchAsync("await-constant", n, () => sumConstants(n), 7 * n);
    }
}

main();
