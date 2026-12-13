using UniSpring.Data;
using UnityEngine;

namespace UniSpringSmoke
{
    [ConfigurationProperties("PlayerSettingsAsset", Required = true)]
    public sealed class PlayerSettingsAsset : ScriptableObject
    {
        public int Capacity;
    }
}
