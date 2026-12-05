namespace Cpp2Cs;

static class EngineEffects
{
    public static bool Observable(string name) => ParentingCall.IsMutation(name) || name is
        "UnityEngine.CoreModule.dll!UnityEngine.GameObject::SetActive(System.Boolean)->System.Void" or
        "UnityEngine.CoreModule.dll!UnityEngine.Behaviour::set_enabled(System.Boolean)->System.Void" or
        "UnityEngine.CoreModule.dll!UnityEngine.Object::Destroy(UnityEngine.Object)->System.Void" or
        "UnityEngine.CoreModule.dll!UnityEngine.Transform::set_position(UnityEngine.Vector3)->System.Void" or
        "UnityEngine.CoreModule.dll!UnityEngine.Transform::set_localPosition(UnityEngine.Vector3)->System.Void" or
        "UnityEngine.CoreModule.dll!UnityEngine.Transform::set_localScale(UnityEngine.Vector3)->System.Void";
}
