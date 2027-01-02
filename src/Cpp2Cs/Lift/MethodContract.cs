using Iced.Intel;

namespace Cpp2Cs;

record LiteralUse(ulong Site, int Width, ulong Bits, string Text);
record BoundArgument(int Position, string Role, string Type, FrameValue? Value)
{
    public bool IsEnum { get; init; }
    public bool IsImplicit { get; init; }
    public FrameValue? SecondValue { get; init; }
}
record DispatchWitness(string Owner, int Slot, FrameValue Receiver, ulong? TableBase, FrameValue? Function, FrameValue? MethodInfo);
record ResultBinding(string Type, Register Register, bool Indirect, FrameValue? Buffer);
record CallSite(ulong Site, string[] Candidates)
{
    internal static string Signature(string candidate)
    {
        int slot = candidate.IndexOf(" slot ", StringComparison.Ordinal);
        return slot < 0 ? candidate : candidate[..slot];
    }

    internal (int Method, int Spec)? DirectTarget { get; init; }
    public BoundArgument[] Arguments { get; init; } = [];
    public int? Slot { get; init; }
    public string? RepeatedInterfaceTarget { get; init; }
    public string? EquivalentGetter { get; init; }
    internal BoundArgument[]? SharedArguments { get; init; }
    internal ulong? StructProducer { get; init; }
    public bool Callvirt { get; init; }
    public DispatchWitness? Dispatch { get; init; }
    public ResultBinding? Result { get; init; }
    public string[] GenericArguments { get; init; } = [];
    public string? GenericDefinition { get; init; }
    public bool IsRuntimeHelper { get; init; }
    public string? RuntimeHelper { get; init; }
}
record FieldAccess(ulong Site, string Receiver, string Field, string Type, OpAccess Access, string? Value)
{
    public string? DeclaringType { get; init; }
    public string? StorageType { get; init; }
    public bool Coalesced { get; init; }
    internal string? StoredOrigin { get; init; }
    public bool EnumStringCopyBack { get; init; }
    public string? RmwOp { get; init; }
    public bool IsWrite => Access is OpAccess.Write or OpAccess.ReadWrite or OpAccess.CondWrite or OpAccess.ReadCondWrite;
}
record ReturnSite(ulong Site, string Type, string? Value)
{
    public ulong? SourceCall { get; init; }
    public FrameValue? StringValue { get; init; }
    public string? StorageType { get; init; }
}
record Predicate(ulong Site, Instruction? Flags, Mnemonic Condition, ulong Taken, ulong Fallthrough, FlowEdge[] Arms)
{
    public string? BoolCall { get; init; }
    internal string? BoolParameter { get; init; }
    internal bool InvertedParameter { get; init; }
    internal BitCondition? Bits { get; init; }
    public bool IsNullTrap { get; init; }
}
record BoolGuardBranch(ulong Site, string Kind, string Key, ulong TrueTarget, ulong FalseTarget);
record NumericCompare(
    ulong Site,
    string Kind,
    string OperandKey,
    bool IsFloat,
    bool IsEquality,
    double FloatConstant,
    long IntConstant,
    long IntCutPoint,
    string ConstantText,
    ulong FirstTarget,
    ulong SecondTarget,
    bool? DirectBoolOnSecond = null,
    string? DirectBoolFieldWrite = null);
record ArithmeticOp(
    ulong Site,
    string Kind,
    string Family,
    string Operator,
    string OperandKey,
    double FloatConstant,
    long IntConstant,
    string ConstantText,
    string? RmwFieldKey = null);
record NullTrapCheck(ulong Site, string Origin, ulong? Block = null);
record GuardedTrap(NullBranch Guard, ulong Block);
record NullBranch(ulong Site, string Origin, ulong NullTarget, ulong NonNullTarget, bool Unity = false);
record ArrayElement(ulong Site, ulong Allocation, int Index, FrameValue? Value);
record ElementWrite(ulong Site, string? Receiver);
record ArrayIndexLoad(ulong Site, string Array, string Index, int Offset);
record SwitchCaseFieldWrite(long CaseValue, string[] Fields, ulong Site, ulong[]? WriteSites = null);
record VectorAxisCompare(ulong Site, string LeftSource, string LeftAxis, string RightSource, string RightAxis, string? Relation, bool IsReturnOrGuard);
record CollectionAddLiteral(ulong Site, string ElementType, int Value);
record TailMergeCallArgs(ulong Site, string Callee, int ArgSlot, int[] DistinctNativeImmediates);
record CallArgLiteral(ulong Site, string Callee, int ArgSlot, int Value);
record CallArgSlot(string Callee, int ArgSlot);
record GuardReturnChoice(ulong Site, string Callee, int TrueValue, int FalseValue);
record QueryCallSite(ulong Site, string Callee);
record FloatCut(ulong Site, string Key, string Type, int Outcomes, double Limit, int Width);
record NumericTest(ulong Site, string Left, string Right, int Outcomes);
record BoolOperands(string Left, string Right);
record FieldTest(ulong Site, ulong Read, string Field, string Type, string? Constant, int Outcomes);
record FloatThresholdCompare(ulong Site, ulong Read, string Field, string Type, int Width, ulong Bits, string Text);
record StringSink(ulong Store, ulong Call, string Target, int Parameter, FrameValue? Value = null);
record SlotUse(ulong Site, Usage Usage);
record Obligation(ulong Site, string Reason);
record DelegateBinding(ulong Site, string Constructor, FrameValue? Target, string Method)
{
    internal bool DirectPointer { get; init; }
}
record DelegateInvokeSite(ulong Site, string DeclaringType, string Field, string DelegateType);
record VectorUse(ulong Site, string Axis);
record BodyIdentity(string Image, string DeclaringType, uint Token, int GenericArity, string? OwnerKey);
record ValueSwitch(ulong Site, Register Destination, long[] Cases, bool CaseValue);
record ContractBlock(ulong Start, ulong[] Sites, FlowEdge[] Edges);
record ScalarOperation(ulong Site, string Operator, string Operand, int Width, ulong Bits)
{
    public ulong? LiteralSite { get; init; }
    public string? RightOperand { get; init; }
}
record NumericOperation(ulong Site, string Operator);
record GenericSpecialization(string Signature, ulong Entry, int SpecIndex);
record StateTransition(ulong Site, string State);
record Win64Input(Register Register, string Type, string Origin);
record ScalarMember(FieldAccess Field, string Name, string Type);
record Win64Layout(Win64Input[] Inputs, Dictionary<string, int> Sizes, ScalarMember[] Members)
{
    public HashSet<ulong> SingleSignMasks { get; init; } = [];
    public HashSet<ulong> DoubleSignMasks { get; init; } = [];
}

record MethodContract(string Key, string Signature, ulong Entry, BodyIdentity Identity)
{
    internal Win64Layout? Layout { get; init; }
    internal Dictionary<ulong, (FrameValue? Left, FrameValue? Right)>? Comparisons { get; init; }
    public GenericSpecialization? Specialization { get; init; }
    public PInvokeInfo? PInvoke { get; init; }
    public ContractBlock[] Flow { get; init; } = [];
    public ScalarOperation[] ScalarOperations { get; init; } = [];
    public NumericOperation[] Operations { get; init; } = [];
    internal Dictionary<ulong, PhysicalMethod>? HandlerTraces { get; init; }
    public BasicBlock[] RawBlocks { get; init; } = [];
    public BasicBlock[] Blocks { get; init; } = [];
    internal FloatCut[] FloatCuts { get; init; } = [];
    public NumericTest[] FloatBranches { get; init; } = [];
    public NumericTest[] MaskTests { get; init; } = [];
    public ulong[] AbsoluteValues { get; init; } = [];
    public BoolOperands? BitTestReturn { get; init; }
    public ValueSwitch[] ValueSwitches { get; init; } = [];
    public SwitchMap[] Switches { get; init; } = [];
    public GuardProjection[] Guards { get; init; } = [];
    public FrameValue[] StringReads { get; init; } = [];
    public StringSink[] StringSinks { get; init; } = [];
    public DiagnosticReload[] DiagnosticReloads { get; init; } = [];
    public LiteralUse[] Literals { get; init; } = [];
    public SlotUse[] Usages { get; init; } = [];
    public SlotUse[] SlotAddresses { get; init; } = [];
    public FieldAccess[] Fields { get; init; } = [];
    public CallSite[] Calls { get; init; } = [];
    public DelegateBinding[] Delegates { get; init; } = [];
    public DelegateInvokeSite[] DelegateInvokes { get; init; } = [];
    public FieldTest[] FieldTests { get; init; } = [];
    public FloatThresholdCompare[] FloatThresholdCompares { get; init; } = [];
    public Predicate[] Predicates { get; init; } = [];
    public BoolGuardBranch[] BoolGuardBranches { get; init; } = [];
    public NumericCompare[] NumericCompares { get; init; } = [];
    public ArithmeticOp[] ArithmeticOps { get; init; } = [];
    public NullTrapCheck[] NullTraps { get; init; } = [];
    public GuardedTrap[] GuardedTraps { get; init; } = [];
    public NullBranch[] NullBranches { get; init; } = [];
    internal ArrayElement[] Initializers { get; init; } = [];
    public ElementWrite[] ElementWrites { get; init; } = [];
    public ArrayIndexLoad[] ArrayIndexLoads { get; init; } = [];
    public SwitchCaseFieldWrite[] SwitchCaseWrites { get; init; } = [];
    public VectorAxisCompare[] VectorAxisCompares { get; init; } = [];
    public CollectionAddLiteral[] CollectionAddLiterals { get; init; } = [];
    public string[] UnresolvedCollectionAddTypes { get; init; } = [];
    public bool CollectionAddPartial { get; init; }
    public TailMergeCallArgs[] TailMergeCallArgs { get; init; } = [];
    public CallArgLiteral[] CallArgLiterals { get; init; } = [];
    public CallArgSlot[] UnresolvedCallArgSlots { get; init; } = [];
    public int[] TailMergeReturnValues { get; init; } = [];
    public int[] ReturnConstants { get; init; } = [];
    public bool ReturnConstantsPartial { get; init; }
    public GuardReturnChoice[] GuardReturnChoices { get; init; } = [];
    public QueryCallSite[] ConsumedQueryCalls { get; init; } = [];
    public QueryCallSite[] DiscardedQueryCalls { get; init; } = [];
    public VectorUse[] Vectors { get; init; } = [];
    public ReturnSite[] Returns { get; init; } = [];
    public Obligation[] Unknowns { get; init; } = [];
    public RuntimeFunction[] Fragments { get; init; } = [];
    public EhCallSite[] CallSites { get; init; } = [];
    public EhTryBlock[] TryBlocks { get; init; } = [];
    public bool CompleteExtent { get; init; }
    public bool OpaqueHandler { get; init; }
    public bool WritesReceiver { get; init; }
    public bool HasDoubleToUInt64 { get; init; }
    public StateTransition[] Transitions { get; init; } = [];
}
