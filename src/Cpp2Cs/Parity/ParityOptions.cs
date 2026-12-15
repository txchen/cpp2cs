namespace Cpp2Cs;

record ParityOptions(bool IncludeDebug, bool CheckFloatMultiplicity, string[] DebugMethods, string[] CriticalCalls, string[] LogCalls, string[] StringCalls, string[] ShimAssemblies, string[] VectorConsumers, bool ExtraGameCalls = false)
{
    public string Hash => Reports.Digest(new { Version = "cpp2cs.m4.10", Options = new object[] { IncludeDebug, CheckFloatMultiplicity, DebugMethods, CriticalCalls, LogCalls, StringCalls, ShimAssemblies, VectorConsumers, ExtraGameCalls } });

    public bool Downgrade(string signature, string name, bool callback) => !IncludeDebug && (DebugMethods.Contains(signature, StringComparer.Ordinal) || callback && name is ("OnDrawGizmos" or "OnDrawGizmosSelected" or "OnValidate"));
}
