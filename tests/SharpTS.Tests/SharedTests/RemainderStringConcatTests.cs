using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

public class RemainderStringConcatTests
{
    internal const string PrefixAndSuffixSource = """
        function labels(value: number, count: number): string {
            let left: string = "";
            let right: string = "";
            for (let i: number = 0; i < count; i++) {
                left = "left" + (value % 4);
                right = (value % 4) + "right";
            }
            return left + "/" + right;
        }
        const message: any = JSON.parse('{"v":"7.25","count":12}');
        console.log(labels(6, message.count));
        console.log(labels(-0, message.count));
        console.log(labels(-5, message.count));
        console.log(labels(3.75, message.count));
        console.log(labels(NaN, message.count));
        console.log(labels(Infinity, message.count));
        console.log(labels(message.v, message.count));
        """;

    internal const string IncrementingOperandSource = """
        function example(): string {
            let n: number = 0;
            let result: string = "";
            for (let i: number = 0; i < 15; i++) {
                const prefix = "p" + (n++ % 2);
                const suffix = (n++ % -2) + "s";
                result = result + prefix + suffix;
            }
            return result + "/" + n;
        }
        console.log(example());
        """;

    [Theory, ModeData]
    public void PrefixAndSuffixPreserveTheRemainder(ExecutionMode mode)
    {
        Assert.Equal("left2/2right\nleft0/0right\nleft-1/-1right\nleft3.75/3.75right\n" +
            "leftNaN/NaNright\nleftNaN/NaNright\nleft3.25/3.25right\n", TestHarness.Run(PrefixAndSuffixSource, mode));
    }

    [Theory, ModeData]
    public void RepeatedRemaindersEvaluateTheNumberOncePerVisit(ExecutionMode mode)
    {
        Assert.Equal(string.Concat(Enumerable.Repeat("p01s", 15)) + "/30\n", TestHarness.Run(IncrementingOperandSource, mode));
    }
}
