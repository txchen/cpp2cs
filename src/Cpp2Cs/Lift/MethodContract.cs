using Iced.Intel;

namespace Cpp2Cs;

record LiteralUse(ulong Site, int Width, ulong Bits, string Text);
record BoundArgument(int Position, string Role, string Type, FrameValue? Value);
record DispatchWitness(string Owner, int Slot, FrameValue Receiver, ulong? TableBase, FrameValue? Function, FrameValue? MethodInfo);
record ResultBinding(string Type, Register Register, bool Indirect, FrameValue? Buffer);
record CallSite(ulong Site, string[] Candidates)
{
    public BoundArgument[] Arguments { get; init; } = [];
    public int? Slot { get; init; }
    public DispatchWitness? Dispatch { get; init; }
    public ResultBinding? Result { get; init; }
    public string[] GenericArguments { get; init; } = [];
}
record FieldAccess(ulong Site, string Receiver, string Field, string Type, OpAccess Access, string? Value);
record ReturnSite(ulong Site, string Type, string? Value);
record Predicate(ulong Site, Instruction? Flags, Mnemonic Condition, ulong Taken, ulong Fallthrough, FlowEdge[] Arms);
record SlotUse(ulong Site, Usage Usage);
record Obligation(ulong Site, string Reason);
record DelegateBinding(ulong Site, string Constructor, FrameValue? Target, string Method);
record VectorUse(ulong Site, string Axis);
record BodyIdentity(string Image, string DeclaringType, uint Token, int GenericArity, string? OwnerKey);
record ValueSwitch(ulong Site, Register Destination, long[] Cases, bool CaseValue);
record StateTransition(ulong Site, string State);
record MethodContract(string Key, string Signature, ulong Entry, BodyIdentity Identity)
{
    public BasicBlock[] RawBlocks { get; init; } = [];
    public BasicBlock[] Blocks { get; init; } = [];
    public ValueSwitch[] ValueSwitches { get; init; } = [];
    public SwitchMap[] Switches { get; init; } = [];
    public GuardProjection[] Guards { get; init; } = [];
    public LiteralUse[] Literals { get; init; } = [];
    public SlotUse[] Usages { get; init; } = [];
    public FieldAccess[] Fields { get; init; } = [];
    public CallSite[] Calls { get; init; } = [];
    public DelegateBinding[] Delegates { get; init; } = [];
    public Predicate[] Predicates { get; init; } = [];
    public VectorUse[] Vectors { get; init; } = [];
    public ReturnSite[] Returns { get; init; } = [];
    public Obligation[] Unknowns { get; init; } = [];
    public RuntimeFunction[] Fragments { get; init; } = [];
    public bool CompleteExtent { get; init; }
    public bool OpaqueHandler { get; init; }
    public StateTransition[] Transitions { get; init; } = [];
}
