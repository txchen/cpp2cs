using Xunit;
using Cpp2Cs;

namespace Cpp2Cs.Tests;

public class AlignedCallTests
{
    static MethodContract Body() => new("Sample", "", 0, new("Sample.dll", "View", 1, 0, null)) { CompleteExtent = true };

    [CatalogTheory]
    [InlineData("System.Int32", "integer", 20, 0, "CALL_SMALL_INT_ARG_MISMATCH")]
    [InlineData("System.Int32", "integer", 200, 0, "CALL_INT_ID_MISSING")]
    [InlineData("System.Boolean", "integer", 1, 0, "BOOL_ARG_INVERSION")]
    [InlineData("System.Boolean", "integer", 1, 4, "STACK_BOOL_ARG_MISMATCH")]
    [InlineData("System.String", "string", 1, 1, "CALL_STRING_ARG_MISMATCH")]
    [InlineData("System.Single", "scalar", 1073741824, 1, "CALL_FLOAT_ARG_MISMATCH")]
    public void RequireAlignedLiteralWitnesses(string type, string kind, ulong value, int position, string code)
    {
        MethodContract Call(FrameValue? argument) => Body() with { Calls = [new CallSite(10, ["Update"]) { Result = new("System.Void", default, false, null), Arguments = [new(position, "value", type, argument)] }] };
        var before = new FrameValue(kind, "before", value);
        if (kind == "scalar")
        {
            var left = new CallFrame();
            var right = new CallFrame();
            left.Assign(Iced.Intel.Register.XMM1, before with { LiteralSite = 10 });
            right.Assign(Iced.Intel.Register.XMM1, before with { LiteralSite = 20 });
            Assert.True(left.Meet(right));
            Assert.Equal(before, left.Value(Iced.Intel.Register.XMM1));
            Assert.False(left.Meet(right));
            before = left.Value(Iced.Intel.Register.XMM1)!;
        }
        var expected = Call(before);
        Assert.Empty(AlignedCallParity.Compare(expected, expected, 0));
        Assert.Equal(code, Assert.Single(AlignedCallParity.Compare(expected, Call(new(kind, "after", 0)), 0)).Code);
        Assert.Empty(AlignedCallParity.Compare(expected, Call(null), 0));
    }

    [CatalogTheory]
    [InlineData("INLINED_FOREIGN_FIELD_READ_MISSING")]
    public void CompareTheAnchorReceiverOfTheGetter(string code)
    {
        MethodContract Read(string origin) => Body() with
        {
            Fields = [new FieldAccess(5, "result:4", "Anchor", "View", Iced.Intel.OpAccess.Read, null) { DeclaringType = "Projection" }],
            Calls = [new CallSite(4, ["Sample.dll!Projection::get_Current()->Projection"]) { Result = new("Projection", default, false, null) }, new CallSite(8, ["Sample.dll!View::get_Position()->System.Single"]) { Result = new("System.Single", default, false, null), Arguments = [new(0, "receiver", "View", new("receiver", "View", Origin: origin))] }]
        };
        var anchor = Read("result:4.Anchor");
        Assert.Empty(AlignedCallParity.Compare(anchor, anchor, 0));
        Assert.Equal(code, Assert.Single(AlignedCallParity.Compare(anchor, Read("this"), 0)).Code);
        Assert.Empty(AlignedCallParity.Compare(anchor with { Fields = [] }, Read("this"), 0));
    }

    [CatalogTheory]
    [InlineData("ISIL_TRUNCATED_SIZE_GAP")]
    public void CountOwnedBytesOnceAcrossFragments(string code)
    {
        var partial = Body() with { CompleteExtent = false, Fragments = [new(100, 400, 0), new(200, 400, 0), new(500, 800, 0)] };
        Assert.Equal(code, Assert.Single(ExtentParity.Compare(partial, 30)).Code);
        Assert.Empty(ExtentParity.Compare(partial, 31));
        Assert.Empty(ExtentParity.Compare(partial with { CompleteExtent = true }, 30));
    }
}
