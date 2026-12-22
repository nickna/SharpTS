using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

public sealed class ClassInstanceStorageTests
{
    [Theory, ModeData]
    public void OwnDataFieldShadowsDeclaredSetterUntilDeleted(ExecutionMode mode)
    {
        const string source = """
            let count = 0;
            class Box { set x(v: number) { count += v; } }
            const box: any = new Box();
            Object.defineProperty(box, "x", { value: 1, writable: true, configurable: true });
            box.x = 2;
            console.log(box.x, count);
            box.other = 1;
            box["x"] = 3;
            console.log(box.x, count);
            delete box.x;
            box.x = 4;
            console.log(count);
            """;
        Assert.Equal("2 0\n3 0\n4\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void DotAssignmentRespectsNonWritableFieldBeforeAndAfterAddingAnotherKey(ExecutionMode mode)
    {
        const string source = """
            class Box { x = 1; }
            const box: any = new Box();
            Object.defineProperty(box, "x", { writable: false });
            box.x = 2;
            console.log(box.x);
            box.other = 1;
            box.x = 3;
            console.log(box.x);
            function strictWrite(target: any) {
                "use strict";
                try { target.x = 4; }
                catch (error) { console.log(error instanceof TypeError); }
            }
            strictWrite(box);
            console.log(box.x);
            """;
        Assert.Equal("1\n1\ntrue\n1\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void FreezingOrSealingInstanceMakesOwnAccessorNonConfigurable(ExecutionMode mode)
    {
        const string source = """
            class Box {}
            function read() { return 1; }
            for (const freeze of [true, false]) {
                const box: any = new Box();
                Object.defineProperty(box, "x", { get: read, configurable: true });
                if (freeze) Object.freeze(box);
                else Object.seal(box);
                const desc = Object.getOwnPropertyDescriptor(box, "x")!;
                console.log(desc.configurable, desc.get === read, box.x);
            }
            """;
        Assert.Equal("false true 1\nfalse true 1\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void FrozenAccessorKeepsItsGetterAndSetterAfterPromotion(ExecutionMode mode)
    {
        const string source = """
            class Box {}
            const box: any = new Box();
            let value = 1;
            function read() { return value; }
            Object.defineProperty(box, "x", {
                get: read, set(v: number) { value = v; }, configurable: true
            });
            box.other = 2;
            Object.freeze(box);
            console.log(Reflect.defineProperty(box, "x", { get: read }));
            console.log(Reflect.defineProperty(box, "x", { get() { return 99; } }));
            box.x = 3;
            console.log(box.x, Object.keys(box).join(","));
            """;
        Assert.Equal("true\nfalse\n3 other\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void FrozenInstanceAcceptsOnlyCompatibleRedefinitions(ExecutionMode mode)
    {
        const string source = """
            class Box { x = 1; }
            const box: any = new Box();
            Object.freeze(box);
            console.log(Reflect.defineProperty(box, "x", { value: 1 }));
            console.log(Reflect.defineProperty(box, "x", {}));
            console.log(Reflect.defineProperty(box, "x", { value: 2 }));
            console.log(Reflect.defineProperty(box, "other", { value: 1 }));
            console.log(box.x);
            """;
        Assert.Equal("true\ntrue\nfalse\nfalse\n1\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void RetainedInstancesPreservePublicIdentityAndPrivateBrand(ExecutionMode mode)
    {
        const string source = """
            class Item {
                #value = 1;
                ref = {};
                read() { return this.#value; }
            }
            const kept = [new Item(), new Item()];
            const first: any = kept[0];
            const ref = first.ref;
            first.other = kept[1];
            console.log(ref === first.ref, first.other === kept[1], first.read());
            console.log(kept[1].ref === ref, Object.keys(first).join(","));
            """;
        Assert.Equal("true true 1\nfalse ref,other\n", TestHarness.Run(source, mode));
    }
}
