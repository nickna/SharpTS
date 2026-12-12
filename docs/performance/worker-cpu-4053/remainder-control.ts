import { bench } from "../../../benchmarks/cross-runtime/scripts/lib/bench.ts";
function total(seed: number): number {
    let value: number = seed;
    let sum: number = 0;
    for (let i: number = 0; i < 100000; i++) {
        value = value + 17;
        sum = sum + value % 97;
    }
    return sum;
}
bench("remainder-positive", 100000, () => total(107), 4800041.0);
bench("remainder-fractional", 100000, () => total(107.375), 4837541.0);
bench("remainder-negative", 100000, () => total(-2000000.5), -4849989.0);
bench("remainder-above-guard", 100000, () => total(9007199254740992.0), 4800060.0);
