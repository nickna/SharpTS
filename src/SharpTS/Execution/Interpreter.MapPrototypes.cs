using SharpTS.Runtime.BuiltIns;
using SharpTS.Runtime.Types;

namespace SharpTS.Execution;

public partial class Interpreter
{
    private SharpTSObject? _mapPrototype;
    private SharpTSObject? _weakMapPrototype;

    internal SharpTSObject GetMapPrototype(bool weak)
    {
        ref var slot = ref (weak ? ref _weakMapPrototype : ref _mapPrototype);
        if (slot is not null) return slot;

        var prototype = new SharpTSObject([]) { Prototype = GetObjectPrototype() };
        prototype.DefineProperty("constructor", new SharpTSPropertyDescriptor(
            _globalConstants[weak ? BuiltInNames.WeakMap : BuiltInNames.Map],
            writable: true, enumerable: false, configurable: true));
        foreach (bool computed in new[] { false, true })
        {
            var method = MapBuiltIns.CreateInsertionMethod(weak, computed);
            prototype.DefineProperty(method.Name, new SharpTSPropertyDescriptor(
                method, writable: true, enumerable: false, configurable: true));
        }
        return slot = prototype;
    }
}
