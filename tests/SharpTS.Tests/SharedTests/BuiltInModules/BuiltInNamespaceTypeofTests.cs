using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests.BuiltInModules;

public class BuiltInNamespaceTypeofTests
{
    [Theory, ModeData]
    public void BufferConstantsAndBase64Helpers(ExecutionMode mode)
    {
        var output = Run(mode, """
            import * as buffer from 'buffer';
            console.log(typeof buffer.constants, typeof buffer.kMaxLength,
                typeof buffer.kStringMaxLength, typeof buffer.INSPECT_MAX_BYTES);
            console.log(typeof buffer.atob, typeof buffer.btoa);
            """);

        Assert.Equal("object number number number\nfunction function\n", output);
    }

    [Theory, ModeData]
    public void WorkerThreadPropertiesOnMainThread(ExecutionMode mode)
    {
        var output = Run(mode, """
            import * as threads from 'worker_threads';
            console.log(typeof threads.isMainThread, typeof threads.threadId);
            console.log(typeof threads.workerData, typeof threads.parentPort, typeof threads.Worker);
            """);

        Assert.Equal("boolean number\nobject object function\n", output);
    }

    [Theory, ModeData]
    public void FileSystemAndStreamNamespacesExposeObjects(ExecutionMode mode)
    {
        var output = Run(mode, """
            import * as fs from 'fs';
            import * as fsPromises from 'fs/promises';
            import * as stream from 'stream';
            console.log(typeof fs.constants, typeof fs.promises, typeof fsPromises.constants, typeof stream.promises);
            """);

        Assert.Equal("object object object object\n", output);
    }

    private static string Run(ExecutionMode mode, string source) =>
        TestHarness.RunModules(new() { ["main.ts"] = source }, "main.ts", mode);
}
