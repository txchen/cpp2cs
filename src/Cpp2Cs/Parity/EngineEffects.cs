namespace Cpp2Cs;

static class EngineEffects
{
    public static bool Observable(string name) => ParentingCall.IsMutation(name) || IsDestructiveStorage(name) || name is
        "UnityEngine.CoreModule.dll!UnityEngine.GameObject::SetActive(System.Boolean)->System.Void" or
        "UnityEngine.CoreModule.dll!UnityEngine.Behaviour::set_enabled(System.Boolean)->System.Void" or
        "UnityEngine.CoreModule.dll!UnityEngine.Object::Destroy(UnityEngine.Object)->System.Void" or
        "UnityEngine.CoreModule.dll!UnityEngine.Transform::set_position(UnityEngine.Vector3)->System.Void" or
        "UnityEngine.CoreModule.dll!UnityEngine.Transform::set_localPosition(UnityEngine.Vector3)->System.Void" or
        "UnityEngine.CoreModule.dll!UnityEngine.Transform::set_localScale(UnityEngine.Vector3)->System.Void";

    static bool IsDestructiveStorage(string name)
    {
        int bang = name.IndexOf('!');
        if (bang <= 0) return false;
        string assembly = name[..bang], member = name[(bang + 1)..];
        return member switch
        {
            "System.IO.File::Delete(System.String)->System.Void" or
            "System.IO.Directory::Delete(System.String)->System.Void" or
            "System.IO.Directory::Delete(System.String,System.Boolean)->System.Void" =>
                assembly is "mscorlib.dll" or "netstandard.dll" or "System.Runtime.dll" or "System.Private.CoreLib.dll" or "System.IO.FileSystem.dll",
            "UnityEngine.PlayerPrefs::DeleteKey(System.String)->System.Void" or
            "UnityEngine.PlayerPrefs::DeleteAll()->System.Void" =>
                assembly is "UnityEngine.CoreModule.dll" or "UnityEngine.dll",
            _ => false
        };
    }
}
