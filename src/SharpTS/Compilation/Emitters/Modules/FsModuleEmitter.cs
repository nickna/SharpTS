using System.Reflection;
using System.Reflection.Emit;
using SharpTS.Parsing;
using static SharpTS.Compilation.Emitters.Modules.ModuleExport;

namespace SharpTS.Compilation.Emitters.Modules;

/// <summary>
/// Emits IL code for the Node.js 'fs' module (sync APIs only).
/// Methods wrap .NET file I/O with Node.js-compatible error handling.
/// </summary>
public sealed class FsModuleEmitter : IBuiltInModuleEmitter
{
    // Registered under the primitive:fs key — the user-facing 'fs' specifier is
    // served by stdlib/node/fs.ts, which imports from this primitive.
    public string ModuleName => "primitive:fs";

    private static readonly ModuleExportCatalog _exports = new(
        "existsSync", "readFileSync", "writeFileSync", "appendFileSync",
        "unlinkSync", "mkdirSync", "rmdirSync", "readdirSync",
        "statSync", "lstatSync", "statRaw", "lstatRaw", "fstatRaw",
        "renameSync", "copyFileSync", "accessSync",
        "chmodSync", "chownSync", "lchownSync", "truncateSync",
        "symlinkSync", "readlinkSync", "realpathSync", "utimesSync",
        // File descriptor APIs
        "openSync", "closeSync", "readSync", "writeSync", "fstatSync", "ftruncateSync",
        // Long-tail fd primitives (#976)
        "fsyncSync", "fdPath", "statfsRaw",
        // Directory utilities
        "mkdtempSync", "opendirSync",
        // Hard links
        "linkSync",
        Property("constants"),
        // Stream factories
        "createReadStream", "createWriteStream",
        // Watch APIs
        "watch", "watchFile", "unwatchFile",
        // fs.promises namespace
        Property("promises"));

    public IReadOnlyList<string> GetExportedMembers() => _exports.Names;
    public bool IsExportedProperty(string memberName) => _exports.IsProperty(memberName);

    public bool TryEmitMethodCall(IEmitterContext emitter, string methodName, List<Expr> arguments)
    {
        return methodName switch
        {
            "existsSync" => EmitExistsSync(emitter, arguments),
            "readFileSync" => EmitReadFileSync(emitter, arguments),
            "writeFileSync" => EmitWriteFileSync(emitter, arguments),
            "appendFileSync" => EmitAppendFileSync(emitter, arguments),
            "unlinkSync" => EmitUnlinkSync(emitter, arguments),
            "mkdirSync" => EmitMkdirSync(emitter, arguments),
            "rmdirSync" => EmitRmdirSync(emitter, arguments),
            "readdirSync" => EmitReaddirSync(emitter, arguments),
            "statSync" => EmitStatSync(emitter, arguments),
            "lstatSync" => EmitLstatSync(emitter, arguments),
            "statRaw" => EmitStatRawOp(emitter, arguments, emitter.Context.Runtime!.RequireFileSystem().StatRaw),
            "lstatRaw" => EmitStatRawOp(emitter, arguments, emitter.Context.Runtime!.RequireFileSystem().LstatRaw),
            "fstatRaw" => EmitStatRawOp(emitter, arguments, emitter.Context.Runtime!.RequireFileSystem().FstatRaw),
            "renameSync" => EmitRenameSync(emitter, arguments),
            "copyFileSync" => EmitCopyFileSync(emitter, arguments),
            "accessSync" => EmitAccessSync(emitter, arguments),
            "chmodSync" => EmitChmodSync(emitter, arguments),
            "chownSync" => EmitChownSync(emitter, arguments),
            "lchownSync" => EmitLchownSync(emitter, arguments),
            "truncateSync" => EmitTruncateSync(emitter, arguments),
            "symlinkSync" => EmitSymlinkSync(emitter, arguments),
            "readlinkSync" => EmitReadlinkSync(emitter, arguments),
            "realpathSync" => EmitRealpathSync(emitter, arguments),
            "utimesSync" => EmitUtimesSync(emitter, arguments),
            // File descriptor APIs
            "openSync" => EmitOpenSync(emitter, arguments),
            "closeSync" => EmitCloseSync(emitter, arguments),
            "readSync" => EmitReadSync(emitter, arguments),
            "writeSync" => EmitWriteSync(emitter, arguments),
            "fstatSync" => EmitFstatSync(emitter, arguments),
            "ftruncateSync" => EmitFtruncateSync(emitter, arguments),
            // Long-tail fd primitives (#976)
            "fsyncSync" => EmitFsyncSync(emitter, arguments),
            "fdPath" => EmitFdPath(emitter, arguments),
            "statfsRaw" => EmitStatfsRaw(emitter, arguments),
            // Directory utilities
            "mkdtempSync" => EmitMkdtempSync(emitter, arguments),
            "opendirSync" => EmitOpendirSync(emitter, arguments),
            // Hard links
            "linkSync" => EmitLinkSync(emitter, arguments),
            // Stream factories
            "createReadStream" => EmitCreateReadStream(emitter, arguments),
            "createWriteStream" => EmitCreateWriteStream(emitter, arguments),
            // Watch APIs
            "watch" => EmitWatch(emitter, arguments),
            "watchFile" => EmitWatchFile(emitter, arguments),
            "unwatchFile" => EmitUnwatchFile(emitter, arguments),
            _ => false
        };
    }

    public bool TryEmitPropertyGet(IEmitterContext emitter, string propertyName)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        if (propertyName == "constants")
        {
            il.Emit(OpCodes.Call, ctx.Runtime!.RequireFileSystem().GetConstants);
            return true;
        }

        if (propertyName == "promises")
        {
            il.Emit(OpCodes.Call, ctx.Runtime!.RequireFileSystemAsync().GetPromisesNamespace);
            return true;
        }

        return false;
    }

    private static bool EmitExistsSync(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        if (arguments.Count == 0)
        {
            il.Emit(OpCodes.Ldc_I4_0); // false
            il.Emit(OpCodes.Box, ctx.Types.Boolean);
            return true;
        }

        // Emit path argument
        emitter.EmitExpression(arguments[0]);
        emitter.EmitBoxIfNeeded(arguments[0]);

        // Call runtime helper: FsExistsSync(object path) -> bool
        il.Emit(OpCodes.Call, ctx.Runtime!.RequireFileSystem().ExistsSync);
        il.Emit(OpCodes.Box, ctx.Types.Boolean);
        return true;
    }

    private static bool EmitReadFileSync(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        if (arguments.Count == 0)
        {
            // No path - throw error at runtime
            il.Emit(OpCodes.Ldstr, "");
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Call, ctx.Runtime!.RequireFileSystem().ReadFileSync);
            return true;
        }

        // Emit path
        emitter.EmitExpression(arguments[0]);
        emitter.EmitBoxIfNeeded(arguments[0]);

        // Emit encoding (null if not provided)
        if (arguments.Count >= 2)
        {
            emitter.EmitExpression(arguments[1]);
            emitter.EmitBoxIfNeeded(arguments[1]);
        }
        else
        {
            il.Emit(OpCodes.Ldnull);
        }

        // Call runtime helper: FsReadFileSync(object path, object? encoding) -> object
        il.Emit(OpCodes.Call, ctx.Runtime!.RequireFileSystem().ReadFileSync);
        return true;
    }

    private static bool EmitWriteFileSync(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        if (arguments.Count < 2)
        {
            il.Emit(OpCodes.Ldnull);
            return true;
        }

        // Emit path
        emitter.EmitExpression(arguments[0]);
        emitter.EmitBoxIfNeeded(arguments[0]);

        // Emit data
        emitter.EmitExpression(arguments[1]);
        emitter.EmitBoxIfNeeded(arguments[1]);

        // Emit encoding/options (null if not provided)
        if (arguments.Count >= 3)
        {
            emitter.EmitExpression(arguments[2]);
            emitter.EmitBoxIfNeeded(arguments[2]);
        }
        else
        {
            il.Emit(OpCodes.Ldnull);
        }

        // Call runtime helper: FsWriteFileSync(object path, object data, object? encoding)
        il.Emit(OpCodes.Call, ctx.Runtime!.RequireFileSystem().WriteFileSync);
        il.Emit(OpCodes.Ldnull); // undefined return
        return true;
    }

    private static bool EmitAppendFileSync(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        if (arguments.Count < 2)
        {
            il.Emit(OpCodes.Ldnull);
            return true;
        }

        // Emit path
        emitter.EmitExpression(arguments[0]);
        emitter.EmitBoxIfNeeded(arguments[0]);

        // Emit data
        emitter.EmitExpression(arguments[1]);
        emitter.EmitBoxIfNeeded(arguments[1]);

        // Emit encoding/options (null if not provided)
        if (arguments.Count >= 3)
        {
            emitter.EmitExpression(arguments[2]);
            emitter.EmitBoxIfNeeded(arguments[2]);
        }
        else
        {
            il.Emit(OpCodes.Ldnull);
        }

        // Call runtime helper: FsAppendFileSync(object path, object data, object? encoding)
        il.Emit(OpCodes.Call, ctx.Runtime!.RequireFileSystem().AppendFileSync);
        il.Emit(OpCodes.Ldnull); // undefined return
        return true;
    }

    private static bool EmitUnlinkSync(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        if (arguments.Count == 0)
        {
            il.Emit(OpCodes.Ldnull);
            return true;
        }

        // Emit path
        emitter.EmitExpression(arguments[0]);
        emitter.EmitBoxIfNeeded(arguments[0]);

        // Call runtime helper: FsUnlinkSync(object path)
        il.Emit(OpCodes.Call, ctx.Runtime!.RequireFileSystem().UnlinkSync);
        il.Emit(OpCodes.Ldnull); // undefined return
        return true;
    }

    private static bool EmitMkdirSync(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        if (arguments.Count == 0)
        {
            il.Emit(OpCodes.Ldnull);
            return true;
        }

        // Emit path
        emitter.EmitExpression(arguments[0]);
        emitter.EmitBoxIfNeeded(arguments[0]);

        // Emit options (null if not provided)
        if (arguments.Count >= 2)
        {
            emitter.EmitExpression(arguments[1]);
            emitter.EmitBoxIfNeeded(arguments[1]);
        }
        else
        {
            il.Emit(OpCodes.Ldnull);
        }

        // Call runtime helper: FsMkdirSync(object path, object? options)
        il.Emit(OpCodes.Call, ctx.Runtime!.RequireFileSystem().MkdirSync);
        il.Emit(OpCodes.Ldnull); // undefined return
        return true;
    }

    private static bool EmitRmdirSync(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        if (arguments.Count == 0)
        {
            il.Emit(OpCodes.Ldnull);
            return true;
        }

        // Emit path
        emitter.EmitExpression(arguments[0]);
        emitter.EmitBoxIfNeeded(arguments[0]);

        // Emit options (null if not provided)
        if (arguments.Count >= 2)
        {
            emitter.EmitExpression(arguments[1]);
            emitter.EmitBoxIfNeeded(arguments[1]);
        }
        else
        {
            il.Emit(OpCodes.Ldnull);
        }

        // Call runtime helper: FsRmdirSync(object path, object? options)
        il.Emit(OpCodes.Call, ctx.Runtime!.RequireFileSystem().RmdirSync);
        il.Emit(OpCodes.Ldnull); // undefined return
        return true;
    }

    private static bool EmitReaddirSync(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        if (arguments.Count == 0)
        {
            // Return empty array
            il.Emit(OpCodes.Newobj, ctx.Types.GetConstructor(ctx.Types.ListOfObject));
            return true;
        }

        // Emit path
        emitter.EmitExpression(arguments[0]);
        emitter.EmitBoxIfNeeded(arguments[0]);

        // Emit options (null if not provided)
        if (arguments.Count >= 2)
        {
            emitter.EmitExpression(arguments[1]);
            emitter.EmitBoxIfNeeded(arguments[1]);
        }
        else
        {
            il.Emit(OpCodes.Ldnull);
        }

        // Call runtime helper: FsReaddirSync(object path, object? options) -> List<object>
        il.Emit(OpCodes.Call, ctx.Runtime!.RequireFileSystem().ReaddirSync);
        return true;
    }

    private static bool EmitStatSync(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        if (arguments.Count == 0)
        {
            il.Emit(OpCodes.Ldnull);
            return true;
        }

        // Emit path
        emitter.EmitExpression(arguments[0]);
        emitter.EmitBoxIfNeeded(arguments[0]);

        // Call runtime helper: FsStatSync(object path) -> object (Stats-like object)
        il.Emit(OpCodes.Call, ctx.Runtime!.RequireFileSystem().StatSync);
        return true;
    }

    // statRaw/lstatRaw/fstatRaw (#977): emit the single arg (path or fd) and call
    // the given raw-record helper, which returns the flat record the TS Stats shapes.
    private static bool EmitStatRawOp(IEmitterContext emitter, List<Expr> arguments, System.Reflection.MethodInfo helper)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;
        if (arguments.Count == 0)
        {
            il.Emit(OpCodes.Ldnull);
            return true;
        }
        emitter.EmitExpression(arguments[0]);
        emitter.EmitBoxIfNeeded(arguments[0]);
        il.Emit(OpCodes.Call, helper);
        return true;
    }

    private static bool EmitRenameSync(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        if (arguments.Count < 2)
        {
            il.Emit(OpCodes.Ldnull);
            return true;
        }

        // Emit old path
        emitter.EmitExpression(arguments[0]);
        emitter.EmitBoxIfNeeded(arguments[0]);

        // Emit new path
        emitter.EmitExpression(arguments[1]);
        emitter.EmitBoxIfNeeded(arguments[1]);

        // Call runtime helper: FsRenameSync(object oldPath, object newPath)
        il.Emit(OpCodes.Call, ctx.Runtime!.RequireFileSystem().RenameSync);
        il.Emit(OpCodes.Ldnull); // undefined return
        return true;
    }

    private static bool EmitCopyFileSync(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        if (arguments.Count < 2)
        {
            il.Emit(OpCodes.Ldnull);
            return true;
        }

        // Emit source path
        emitter.EmitExpression(arguments[0]);
        emitter.EmitBoxIfNeeded(arguments[0]);

        // Emit destination path
        emitter.EmitExpression(arguments[1]);
        emitter.EmitBoxIfNeeded(arguments[1]);

        // Call runtime helper: FsCopyFileSync(object src, object dest)
        il.Emit(OpCodes.Call, ctx.Runtime!.RequireFileSystem().CopyFileSync);
        il.Emit(OpCodes.Ldnull); // undefined return
        return true;
    }

    private static bool EmitAccessSync(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        if (arguments.Count == 0)
        {
            il.Emit(OpCodes.Ldnull);
            return true;
        }

        // Emit path
        emitter.EmitExpression(arguments[0]);
        emitter.EmitBoxIfNeeded(arguments[0]);

        // Emit mode (default to F_OK = 0)
        if (arguments.Count >= 2)
        {
            emitter.EmitExpression(arguments[1]);
            emitter.EmitBoxIfNeeded(arguments[1]);
        }
        else
        {
            il.Emit(OpCodes.Ldc_R8, 0.0);
            il.Emit(OpCodes.Box, ctx.Types.Double);
        }

        // Call runtime helper: FsAccessSync(object path, object mode)
        il.Emit(OpCodes.Call, ctx.Runtime!.RequireFileSystem().AccessSync);
        il.Emit(OpCodes.Ldnull); // undefined return (throws if no access)
        return true;
    }

    private static bool EmitLstatSync(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        if (arguments.Count == 0)
        {
            il.Emit(OpCodes.Ldnull);
            return true;
        }

        // Emit path
        emitter.EmitExpression(arguments[0]);
        emitter.EmitBoxIfNeeded(arguments[0]);

        // Call runtime helper: FsLstatSync(object path) -> object (Stats-like object)
        il.Emit(OpCodes.Call, ctx.Runtime!.RequireFileSystem().LstatSync);
        return true;
    }

    private static bool EmitChmodSync(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        if (arguments.Count < 2)
        {
            il.Emit(OpCodes.Ldnull);
            return true;
        }

        // Emit path
        emitter.EmitExpression(arguments[0]);
        emitter.EmitBoxIfNeeded(arguments[0]);

        // Emit mode
        emitter.EmitExpression(arguments[1]);
        emitter.EmitBoxIfNeeded(arguments[1]);

        // Call runtime helper: FsChmodSync(object path, object mode)
        il.Emit(OpCodes.Call, ctx.Runtime!.RequireFileSystem().ChmodSync);
        il.Emit(OpCodes.Ldnull); // undefined return
        return true;
    }

    private static bool EmitChownSync(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        if (arguments.Count < 3)
        {
            il.Emit(OpCodes.Ldnull);
            return true;
        }

        // Emit path
        emitter.EmitExpression(arguments[0]);
        emitter.EmitBoxIfNeeded(arguments[0]);

        // Emit uid
        emitter.EmitExpression(arguments[1]);
        emitter.EmitBoxIfNeeded(arguments[1]);

        // Emit gid
        emitter.EmitExpression(arguments[2]);
        emitter.EmitBoxIfNeeded(arguments[2]);

        // Call runtime helper: FsChownSync(object path, object uid, object gid)
        il.Emit(OpCodes.Call, ctx.Runtime!.RequireFileSystem().ChownSync);
        il.Emit(OpCodes.Ldnull); // undefined return
        return true;
    }

    private static bool EmitLchownSync(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        if (arguments.Count < 3)
        {
            il.Emit(OpCodes.Ldnull);
            return true;
        }

        // Emit path
        emitter.EmitExpression(arguments[0]);
        emitter.EmitBoxIfNeeded(arguments[0]);

        // Emit uid
        emitter.EmitExpression(arguments[1]);
        emitter.EmitBoxIfNeeded(arguments[1]);

        // Emit gid
        emitter.EmitExpression(arguments[2]);
        emitter.EmitBoxIfNeeded(arguments[2]);

        // Call runtime helper: FsLchownSync(object path, object uid, object gid)
        il.Emit(OpCodes.Call, ctx.Runtime!.RequireFileSystem().LchownSync);
        il.Emit(OpCodes.Ldnull); // undefined return
        return true;
    }

    private static bool EmitTruncateSync(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        if (arguments.Count == 0)
        {
            il.Emit(OpCodes.Ldnull);
            return true;
        }

        // Emit path
        emitter.EmitExpression(arguments[0]);
        emitter.EmitBoxIfNeeded(arguments[0]);

        // Emit length (default to 0)
        if (arguments.Count >= 2)
        {
            emitter.EmitExpression(arguments[1]);
            emitter.EmitBoxIfNeeded(arguments[1]);
        }
        else
        {
            il.Emit(OpCodes.Ldc_R8, 0.0);
            il.Emit(OpCodes.Box, ctx.Types.Double);
        }

        // Call runtime helper: FsTruncateSync(object path, object len)
        il.Emit(OpCodes.Call, ctx.Runtime!.RequireFileSystem().TruncateSync);
        il.Emit(OpCodes.Ldnull); // undefined return
        return true;
    }

    private static bool EmitSymlinkSync(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        if (arguments.Count < 2)
        {
            il.Emit(OpCodes.Ldnull);
            return true;
        }

        // Emit target
        emitter.EmitExpression(arguments[0]);
        emitter.EmitBoxIfNeeded(arguments[0]);

        // Emit path
        emitter.EmitExpression(arguments[1]);
        emitter.EmitBoxIfNeeded(arguments[1]);

        // Emit type (null if not provided)
        if (arguments.Count >= 3)
        {
            emitter.EmitExpression(arguments[2]);
            emitter.EmitBoxIfNeeded(arguments[2]);
        }
        else
        {
            il.Emit(OpCodes.Ldnull);
        }

        // Call runtime helper: FsSymlinkSync(object target, object path, object? type)
        il.Emit(OpCodes.Call, ctx.Runtime!.RequireFileSystem().SymlinkSync);
        il.Emit(OpCodes.Ldnull); // undefined return
        return true;
    }

    private static bool EmitReadlinkSync(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        if (arguments.Count == 0)
        {
            il.Emit(OpCodes.Ldnull);
            return true;
        }

        // Emit path
        emitter.EmitExpression(arguments[0]);
        emitter.EmitBoxIfNeeded(arguments[0]);

        // Call runtime helper: FsReadlinkSync(object path) -> string
        il.Emit(OpCodes.Call, ctx.Runtime!.RequireFileSystem().ReadlinkSync);
        return true;
    }

    private static bool EmitRealpathSync(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        if (arguments.Count == 0)
        {
            il.Emit(OpCodes.Ldnull);
            return true;
        }

        // Emit path
        emitter.EmitExpression(arguments[0]);
        emitter.EmitBoxIfNeeded(arguments[0]);

        // Call runtime helper: FsRealpathSync(object path) -> string
        il.Emit(OpCodes.Call, ctx.Runtime!.RequireFileSystem().RealpathSync);
        return true;
    }

    private static bool EmitUtimesSync(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        if (arguments.Count < 3)
        {
            il.Emit(OpCodes.Ldnull);
            return true;
        }

        // Emit path
        emitter.EmitExpression(arguments[0]);
        emitter.EmitBoxIfNeeded(arguments[0]);

        // Emit atime
        emitter.EmitExpression(arguments[1]);
        emitter.EmitBoxIfNeeded(arguments[1]);

        // Emit mtime
        emitter.EmitExpression(arguments[2]);
        emitter.EmitBoxIfNeeded(arguments[2]);

        // Call runtime helper: FsUtimesSync(object path, object atime, object mtime)
        il.Emit(OpCodes.Call, ctx.Runtime!.RequireFileSystem().UtimesSync);
        il.Emit(OpCodes.Ldnull); // undefined return
        return true;
    }

    #region File Descriptor APIs

    private static bool EmitOpenSync(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        if (arguments.Count < 2)
        {
            il.Emit(OpCodes.Ldnull);
            return true;
        }

        // Emit path
        emitter.EmitExpression(arguments[0]);
        emitter.EmitBoxIfNeeded(arguments[0]);

        // Emit flags
        emitter.EmitExpression(arguments[1]);
        emitter.EmitBoxIfNeeded(arguments[1]);

        // Emit mode (optional, default 0o666 = 438)
        if (arguments.Count >= 3)
        {
            emitter.EmitExpression(arguments[2]);
            emitter.EmitBoxIfNeeded(arguments[2]);
        }
        else
        {
            il.Emit(OpCodes.Ldc_R8, 438.0); // 0o666
            il.Emit(OpCodes.Box, ctx.Types.Double);
        }

        // Call runtime helper: FsOpenSync(object path, object flags, object mode) -> double
        il.Emit(OpCodes.Call, ctx.Runtime!.RequireFileSystem().OpenSync);
        il.Emit(OpCodes.Box, ctx.Types.Double);
        return true;
    }

    private static bool EmitCloseSync(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        if (arguments.Count == 0)
        {
            il.Emit(OpCodes.Ldnull);
            return true;
        }

        // Emit fd
        emitter.EmitExpression(arguments[0]);
        emitter.EmitBoxIfNeeded(arguments[0]);

        // Call runtime helper: FsCloseSync(object fd)
        il.Emit(OpCodes.Call, ctx.Runtime!.RequireFileSystem().CloseSync);
        il.Emit(OpCodes.Ldnull); // undefined return
        return true;
    }

    private static bool EmitReadSync(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        if (arguments.Count < 5)
        {
            il.Emit(OpCodes.Ldnull);
            return true;
        }

        // Emit fd
        emitter.EmitExpression(arguments[0]);
        emitter.EmitBoxIfNeeded(arguments[0]);

        // Emit buffer
        emitter.EmitExpression(arguments[1]);
        emitter.EmitBoxIfNeeded(arguments[1]);

        // Emit offset
        emitter.EmitExpression(arguments[2]);
        emitter.EmitBoxIfNeeded(arguments[2]);

        // Emit length
        emitter.EmitExpression(arguments[3]);
        emitter.EmitBoxIfNeeded(arguments[3]);

        // Emit position
        emitter.EmitExpression(arguments[4]);
        emitter.EmitBoxIfNeeded(arguments[4]);

        // Call runtime helper: FsReadSync(object fd, object buffer, object offset, object length, object position) -> double
        il.Emit(OpCodes.Call, ctx.Runtime!.RequireFileSystem().ReadSync);
        il.Emit(OpCodes.Box, ctx.Types.Double);
        return true;
    }

    private static bool EmitWriteSync(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        if (arguments.Count < 2)
        {
            il.Emit(OpCodes.Ldnull);
            return true;
        }

        // Emit fd
        emitter.EmitExpression(arguments[0]);
        emitter.EmitBoxIfNeeded(arguments[0]);

        // Emit buffer/string
        emitter.EmitExpression(arguments[1]);
        emitter.EmitBoxIfNeeded(arguments[1]);

        // Emit offset (or null)
        if (arguments.Count >= 3)
        {
            emitter.EmitExpression(arguments[2]);
            emitter.EmitBoxIfNeeded(arguments[2]);
        }
        else
        {
            il.Emit(OpCodes.Ldnull);
        }

        // Emit length (or null)
        if (arguments.Count >= 4)
        {
            emitter.EmitExpression(arguments[3]);
            emitter.EmitBoxIfNeeded(arguments[3]);
        }
        else
        {
            il.Emit(OpCodes.Ldnull);
        }

        // Emit position (or null)
        if (arguments.Count >= 5)
        {
            emitter.EmitExpression(arguments[4]);
            emitter.EmitBoxIfNeeded(arguments[4]);
        }
        else
        {
            il.Emit(OpCodes.Ldnull);
        }

        // We need separate methods for buffer and string as they have different signatures
        // Use a generic one that handles both at runtime
        il.Emit(OpCodes.Call, ctx.Runtime!.RequireFileSystem().WriteSyncBuffer);
        il.Emit(OpCodes.Box, ctx.Types.Double);
        return true;
    }

    private static bool EmitFstatSync(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        if (arguments.Count == 0)
        {
            il.Emit(OpCodes.Ldnull);
            return true;
        }

        // Emit fd
        emitter.EmitExpression(arguments[0]);
        emitter.EmitBoxIfNeeded(arguments[0]);

        // Call runtime helper: FsFstatSync(object fd) -> object
        il.Emit(OpCodes.Call, ctx.Runtime!.RequireFileSystem().FstatSync);
        return true;
    }

    private static bool EmitFtruncateSync(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        if (arguments.Count == 0)
        {
            il.Emit(OpCodes.Ldnull);
            return true;
        }

        // Emit fd
        emitter.EmitExpression(arguments[0]);
        emitter.EmitBoxIfNeeded(arguments[0]);

        // Emit length (default 0)
        if (arguments.Count >= 2)
        {
            emitter.EmitExpression(arguments[1]);
            emitter.EmitBoxIfNeeded(arguments[1]);
        }
        else
        {
            il.Emit(OpCodes.Ldc_R8, 0.0);
            il.Emit(OpCodes.Box, ctx.Types.Double);
        }

        // Call runtime helper: FsFtruncateSync(object fd, object len)
        il.Emit(OpCodes.Call, ctx.Runtime!.RequireFileSystem().FtruncateSync);
        il.Emit(OpCodes.Ldnull); // undefined return
        return true;
    }

    // Long-tail fd primitives (#976): fsyncSync (flush), fdPath (fd → path),
    // statfsRaw (filesystem stats). Each emits its single arg and calls the helper.

    private static bool EmitFsyncSync(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;
        if (arguments.Count == 0) { il.Emit(OpCodes.Ldnull); return true; }
        emitter.EmitExpression(arguments[0]);
        emitter.EmitBoxIfNeeded(arguments[0]);
        il.Emit(OpCodes.Call, ctx.Runtime!.RequireFileSystem().FsyncSync);
        il.Emit(OpCodes.Ldnull); // undefined return
        return true;
    }

    private static bool EmitFdPath(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;
        if (arguments.Count == 0) { il.Emit(OpCodes.Ldnull); return true; }
        emitter.EmitExpression(arguments[0]);
        emitter.EmitBoxIfNeeded(arguments[0]);
        il.Emit(OpCodes.Call, ctx.Runtime!.RequireFileSystem().FdPath);
        return true;
    }

    private static bool EmitStatfsRaw(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;
        if (arguments.Count == 0) { il.Emit(OpCodes.Ldnull); return true; }
        emitter.EmitExpression(arguments[0]);
        emitter.EmitBoxIfNeeded(arguments[0]);
        il.Emit(OpCodes.Call, ctx.Runtime!.RequireFileSystem().StatfsRaw);
        return true;
    }

    #endregion

    #region Directory Utilities

    private static bool EmitMkdtempSync(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        if (arguments.Count == 0)
        {
            il.Emit(OpCodes.Ldnull);
            return true;
        }

        // Emit prefix
        emitter.EmitExpression(arguments[0]);
        emitter.EmitBoxIfNeeded(arguments[0]);

        // Call runtime helper: FsMkdtempSync(object prefix) -> string
        il.Emit(OpCodes.Call, ctx.Runtime!.RequireFileSystem().MkdtempSync);
        return true;
    }

    private static bool EmitOpendirSync(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        if (arguments.Count == 0)
        {
            il.Emit(OpCodes.Ldnull);
            return true;
        }

        // Emit path
        emitter.EmitExpression(arguments[0]);
        emitter.EmitBoxIfNeeded(arguments[0]);

        // Call runtime helper: FsOpendirSync(object path) -> object (Dir)
        il.Emit(OpCodes.Call, ctx.Runtime!.RequireFileSystem().OpendirSync);
        return true;
    }

    #endregion

    #region Hard Links

    private static bool EmitLinkSync(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        if (arguments.Count < 2)
        {
            il.Emit(OpCodes.Ldnull);
            return true;
        }

        // Emit existingPath
        emitter.EmitExpression(arguments[0]);
        emitter.EmitBoxIfNeeded(arguments[0]);

        // Emit newPath
        emitter.EmitExpression(arguments[1]);
        emitter.EmitBoxIfNeeded(arguments[1]);

        // Call runtime helper: FsLinkSync(object existingPath, object newPath)
        il.Emit(OpCodes.Call, ctx.Runtime!.RequireFileSystem().LinkSync);
        il.Emit(OpCodes.Ldnull); // undefined return
        return true;
    }

    #endregion

    #region Stream Factories

    private static bool EmitCreateReadStream(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        if (arguments.Count == 0)
        {
            il.Emit(OpCodes.Ldnull);
            return true;
        }

        emitter.EmitExpression(arguments[0]);
        emitter.EmitBoxIfNeeded(arguments[0]);

        if (arguments.Count >= 2)
        {
            emitter.EmitExpression(arguments[1]);
            emitter.EmitBoxIfNeeded(arguments[1]);
        }
        else
        {
            il.Emit(OpCodes.Ldnull);
        }

        il.Emit(OpCodes.Call, ctx.Runtime!.RequireFileSystemStreams().CreateReadStream);
        return true;
    }

    private static bool EmitCreateWriteStream(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        if (arguments.Count == 0)
        {
            il.Emit(OpCodes.Ldnull);
            return true;
        }

        emitter.EmitExpression(arguments[0]);
        emitter.EmitBoxIfNeeded(arguments[0]);

        if (arguments.Count >= 2)
        {
            emitter.EmitExpression(arguments[1]);
            emitter.EmitBoxIfNeeded(arguments[1]);
        }
        else
        {
            il.Emit(OpCodes.Ldnull);
        }

        il.Emit(OpCodes.Call, ctx.Runtime!.RequireFileSystemStreams().CreateWriteStream);
        return true;
    }

    #endregion

    #region Watch APIs

    private static bool EmitWatch(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        // FsWatch(string path, object optionsOrCallback, object callback)
        // Arg 0: path (string — don't box)
        if (arguments.Count > 0)
        {
            emitter.EmitExpression(arguments[0]);
            emitter.EmitConversionForParameter(arguments[0], ctx.Types.String);
        }
        else
            il.Emit(OpCodes.Ldnull);

        // Args 1-2: boxed
        for (int i = 1; i < 3; i++)
        {
            if (i < arguments.Count)
            {
                emitter.EmitExpression(arguments[i]);
                emitter.EmitBoxIfNeeded(arguments[i]);
            }
            else
                il.Emit(OpCodes.Ldnull);
        }

        il.Emit(OpCodes.Call, ctx.Runtime!.RequireFileSystemWatchers().Watch);
        return true;
    }

    private static bool EmitWatchFile(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        // FsWatchFile(string path, object options, object callback)
        if (arguments.Count > 0)
        {
            emitter.EmitExpression(arguments[0]);
            emitter.EmitConversionForParameter(arguments[0], ctx.Types.String);
        }
        else
            il.Emit(OpCodes.Ldnull);

        for (int i = 1; i < 3; i++)
        {
            if (i < arguments.Count)
            {
                emitter.EmitExpression(arguments[i]);
                emitter.EmitBoxIfNeeded(arguments[i]);
            }
            else
                il.Emit(OpCodes.Ldnull);
        }

        il.Emit(OpCodes.Call, ctx.Runtime!.RequireFileSystemWatchers().WatchFile);
        return true;
    }

    private static bool EmitUnwatchFile(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        // FsUnwatchFile(string path)
        if (arguments.Count > 0)
        {
            emitter.EmitExpression(arguments[0]);
            emitter.EmitConversionForParameter(arguments[0], ctx.Types.String);
        }
        else
            il.Emit(OpCodes.Ldnull);

        il.Emit(OpCodes.Call, ctx.Runtime!.RequireFileSystemWatchers().UnwatchFile);
        return true;
    }

    #endregion
}
