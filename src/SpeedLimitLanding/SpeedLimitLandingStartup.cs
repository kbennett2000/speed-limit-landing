using UnityEngine;

namespace SpeedLimitLanding
{
    // Logs once when the main menu first loads, to prove the DLL is installed and running.
    [KSPAddon(KSPAddon.Startup.MainMenu, true)]
    public class SpeedLimitLandingStartup : MonoBehaviour
    {
        private void Start()
        {
            Debug.Log("[SpeedLimitLanding] loaded");
        }
    }
}
