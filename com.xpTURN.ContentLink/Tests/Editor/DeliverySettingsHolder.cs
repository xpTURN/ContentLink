using System;
using UnityEngine;
using xpTURN.ContentLink.Editor;

namespace xpTURN.ContentLink.Tests.Editor
{
    /// <summary>Profiles in a serialized object of their own, to read a settings file through the engine's serializer. In a file of its own name: a ScriptableObject type elsewhere does not come back from the file.</summary>
    public sealed class DeliverySettingsHolder : ScriptableObject
    {
        public ContentBuildSettings.Profile[] profiles = Array.Empty<ContentBuildSettings.Profile>();
    }
}
