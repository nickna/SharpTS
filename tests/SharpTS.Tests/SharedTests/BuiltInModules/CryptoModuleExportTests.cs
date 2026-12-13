using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests.BuiltInModules;

public class CryptoModuleExportTests
{
    [Theory, ModeData]
    public void NamespaceImportExposesCryptoProperties(ExecutionMode mode) =>
        AssertCryptoExports(mode, "main.ts", "import * as crypto from 'crypto';");

    [Theory, ModeData]
    public void DefaultImportExposesCryptoProperties(ExecutionMode mode) =>
        AssertCryptoExports(mode, "main.ts", "import crypto from 'node:crypto';");

    [Theory, ModeData]
    public void ImportAssignmentExposesCryptoProperties(ExecutionMode mode) =>
        AssertCryptoExports(mode, "main.ts", "import crypto = require('crypto');");

    [Theory, ModeData]
    public void CommonJsRequireExposesCryptoProperties(ExecutionMode mode) =>
        AssertCryptoExports(mode, "main.cjs", "const crypto = require('crypto');");

    [Theory, ModeData]
    public void NamedImportsExposePropertiesAndFunctionValues(ExecutionMode mode)
    {
        var files = new Dictionary<string, string>
        {
            ["main.ts"] = """
                import { fips as enabled, constants, ECDH, getFips } from 'crypto';
                const read = getFips;
                console.log(enabled, typeof constants, typeof ECDH, typeof read, read());
                """
        };

        Assert.Equal("false object object function 0\n", TestHarness.RunModules(files, "main.ts", mode));
    }

    private static void AssertCryptoExports(ExecutionMode mode, string entry, string binding)
    {
        // Direct reads can use specialized IL. The alias and Object.keys exercise the namespace object.
        var files = new Dictionary<string, string>
        {
            [entry] = $"""
                {binding}
                const alias = crypto;
                console.log(Object.keys(crypto).includes('fips'));
                console.log(crypto.fips, typeof crypto.fips, typeof crypto.constants, typeof crypto.ECDH);
                console.log(alias.fips, typeof alias.fips, typeof alias.constants, typeof alias.ECDH);
                console.log(typeof crypto.getFips, alias.getFips());
                console.log(typeof crypto.webcrypto, alias.webcrypto.subtle === crypto.subtle);
                """
        };

        Assert.Equal("true\nfalse boolean object object\nfalse boolean object object\nfunction 0\nobject true\n",
            TestHarness.RunModules(files, entry, mode));
    }
}
