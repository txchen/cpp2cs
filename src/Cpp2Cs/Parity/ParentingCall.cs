namespace Cpp2Cs;

static class ParentingCall
{
    const string Owner = "UnityEngine.CoreModule.dll!UnityEngine.Transform::";
    const string Setter = Owner + "set_parent(UnityEngine.Transform)->System.Void";
    const string SetParent = Owner + "SetParent(UnityEngine.Transform)->System.Void";
    const string SetParentWithFlag = Owner + "SetParent(UnityEngine.Transform,System.Boolean)->System.Void";

    public static string Normalize(string name) => name == Setter ? SetParent : name;
    public static bool IsMutation(string name) => name is Setter or SetParent or SetParentWithFlag;
}
