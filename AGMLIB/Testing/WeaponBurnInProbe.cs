#if DEBUG && AGMLIB_LOCAL_TEST_FIXTURES
using UnityEngine.SceneManagement;

namespace Lib.Testing;

// Set AGMLIB_WEAPON_BURN_IN_TEST=1 and AGMLIB_WEAPON_BURN_IN_FLEET to a fleet path.
// Set AGMLIB_WEAPON_BURN_IN_COMPONENT_KEYS to the component save keys separated by "|".
// Mode defaults to editor followed by range. Use AGMLIB_WEAPON_BURN_IN_MODE=range for
// Testing Range alone or =skirmish with AGMLIB_WEAPON_BURN_IN_OPPONENT set to a fleet path.
[TestingComponentFactory(Order = 200)]
public class WeaponBurnInProbeFactory : ITestingComponentFactory
{
    public void CreateTestingComponents(TestingComponentContext context)
    {
        if (Environment.GetEnvironmentVariable("AGMLIB_WEAPON_BURN_IN_TEST") == "1")
            new GameObject("Weapon Burn-In Probe").AddComponent<WeaponBurnInProbe>();
    }
}

internal class WeaponBurnInProbe : MonoBehaviour
{
    private readonly Dictionary<int, string> samples = [];
    private readonly HashSet<string> observedKeys = new(StringComparer.Ordinal);
    private HashSet<string> componentKeys = null!;
    private string mode = "";
    private float sceneStart;
    private int lastScene = -1;

    private IEnumerator Start()
    {
        try
        {
            string keys = Environment.GetEnvironmentVariable("AGMLIB_WEAPON_BURN_IN_COMPONENT_KEYS") ?? "";
            componentKeys = new(keys.Split('|').Select(key => key.Trim()).Where(key => key.Length > 0), StringComparer.Ordinal);
            if (componentKeys.Count == 0)
                throw new InvalidOperationException("Set AGMLIB_WEAPON_BURN_IN_COMPONENT_KEYS to the component save keys.");

            mode = Environment.GetEnvironmentVariable("AGMLIB_WEAPON_BURN_IN_MODE") ?? "editor";
            if (mode is not ("editor" or "range" or "skirmish"))
                throw new InvalidOperationException("Burn-in mode must be editor, range, or skirmish.");

            DontDestroyOnLoad(gameObject);
            float deadline = Time.realtimeSinceStartup + 120f;
            while (!BundleManager.IsInitialized)
            {
                CheckDeadline(deadline, "bundle loading");
                yield return null;
            }

            yield return new WaitForSecondsRealtime(2f);
            var fleet = LoadFleet("AGMLIB_WEAPON_BURN_IN_FLEET");
            Debug.Log($"[BurnInProbe] setup mode={mode} fleet={fleet.Name}");
            if (mode == "editor")
            {
                CrossScenePipe.SetData(new EditFleetData { Fleet = fleet });
                SceneManager.LoadScene((int)SceneRegistry.FleetEditor);
                deadline = Time.realtimeSinceStartup + 45f;
                while (!observedKeys.IsSupersetOf(componentKeys))
                {
                    CheckDeadline(deadline, "editor component loading");
                    yield return null;
                }
                yield return new WaitForSecondsRealtime(13f);
                Debug.Log($"[BurnInProbe] editor complete objects={samples.Count}");
                mode = "range";
            }

            if (mode == "skirmish")
                yield return StartSkirmish(fleet);
            else
                yield return StartRange(fleet);
        }
        finally
        {
            Destroy(gameObject);
        }
    }

    private IEnumerator StartRange(Fleet.FleetSummary fleet)
    {
        CrossScenePipe.SetData(new QuickFleetTestData
        {
            PlayerFleet = fleet,
            TargetFleet = fleet,
            BraindeadTarget = true,
            Map = BundleManager.Instance.GetMap("Stock-Maps/ShootingGalleryInfo")
        });
        SceneManager.LoadScene((int)SceneRegistry.SkirmishLoad);

        float deadline = Time.realtimeSinceStartup + 90f;
        while (SkirmishGameManager.Instance?.CurrentGameState != SkirmishGameState.Running
               || !observedKeys.IsSupersetOf(componentKeys))
        {
            CheckDeadline(deadline, "testing range initialization");
            yield return null;
        }
        yield return new WaitForSecondsRealtime(14f);
        Debug.Log($"[BurnInProbe] range complete objects={samples.Count}");
    }

    private IEnumerator StartSkirmish(Fleet.FleetSummary fleet)
    {
        var opponent = LoadFleet("AGMLIB_WEAPON_BURN_IN_OPPONENT");
        CrossScenePipe.SetData(new Networking.HostSkirmishLobbyData
        {
            LastScene = SceneRegistry.MainMenu,
            IsSinglePlayer = true
        });
        SceneManager.LoadScene((int)SceneRegistry.SkirmishLobby);
        float deadline = Time.realtimeSinceStartup + 45f;
        SkirmishLobbyManager? lobby;
        while ((lobby = FindObjectOfType<SkirmishLobbyManager>()) == null
               || lobby.LobbyLocalPlayer == null || !lobby.Players.Any(player => player.IsBot))
        {
            CheckDeadline(deadline, "skirmish lobby initialization");
            yield return null;
        }

        var bot = lobby.Players.OfType<SkirmishLobbyPlayer>().First(player => player.IsBot);
        lobby.LobbyLocalPlayer.SetSelectedFleet(fleet);
        bot.SetSelectedFleet(opponent);
        bot.SetDifficulty(Game.AI.BotDifficulty.Easy);
        yield return new WaitForSecondsRealtime(2f);
        Debug.Log($"[BurnInProbe] skirmish launch player={lobby.LobbyLocalPlayer.SelectedFleetName} opponent={bot.SelectedFleetName} map={lobby.LobbySettings.SelectedMap?.DisplayName} valid={lobby.AllSettingsValid()}");
        lobby.LaunchGame();

        deadline = Time.realtimeSinceStartup + 90f;
        Game.UI.SkirmishUIDeployment? deployment;
        while ((deployment = FindObjectOfType<Game.UI.SkirmishUIDeployment>()) == null
               || SkirmishGameManager.Instance?.CurrentGameState != SkirmishGameState.ChooseSpawn
               || !observedKeys.IsSupersetOf(componentKeys))
        {
            CheckDeadline(deadline, "skirmish deployment initialization");
            yield return null;
        }

        yield return new WaitForSecondsRealtime(12f);
        Debug.Log("[BurnInProbe] native deployment auto-placement requested");
        deployment.Lock();

        deadline = Time.realtimeSinceStartup + 90f;
        while (SkirmishGameManager.Instance?.CurrentGameState != SkirmishGameState.Running)
        {
            CheckDeadline(deadline, "skirmish arrival");
            yield return null;
        }
        yield return new WaitForSecondsRealtime(14f);
        Debug.Log("[BurnInProbe] skirmish complete");
    }

    private static Fleet.FleetSummary LoadFleet(string variable)
    {
        string? path = Environment.GetEnvironmentVariable(variable);
        if (string.IsNullOrWhiteSpace(path))
            throw new InvalidOperationException($"Set {variable} to a fleet path.");

        var fleet = Fleet.GetSummaryForFleet(new FilePath(path));
        if (fleet == null || fleet.NeedsUpgrade || fleet.HasMixedFactionHulls)
            throw new InvalidOperationException($"Invalid burn-in test fleet in {variable}.");
        return fleet;
    }

    private static void CheckDeadline(float deadline, string phase)
    {
        if (Time.realtimeSinceStartup >= deadline)
            throw new InvalidOperationException($"Burn-in probe timed out during {phase}.");
    }

    private void LateUpdate()
    {
        var scene = SceneManager.GetActiveScene();
        if (scene.handle != lastScene)
        {
            lastScene = scene.handle;
            sceneStart = Time.realtimeSinceStartup;
            samples.Clear();
            observedKeys.Clear();
            Debug.Log($"[BurnInProbe] scene={scene.name} mode={mode}");
        }

        var match = SkirmishGameManager.Instance;
        foreach (DynamicAnimator driver in FindObjectsOfType<DynamicAnimator>())
        {
            var module = driver.GetComponentInParent<HullComponent>();
            if (module == null || !componentKeys.Contains(module.SaveKey))
                continue;
            var ship = driver.GetComponentInParent<ShipController>();
            foreach (Animator animator in driver.GetComponentsInChildren<Animator>())
            {
                if (animator.runtimeAnimatorController == null
                    || !animator.parameters.Any(parameter => parameter.name == "OpenControl" && parameter.type == AnimatorControllerParameterType.Bool))
                    continue;

                observedKeys.Add(module.SaveKey);
                var state = animator.GetCurrentAnimatorStateInfo(0);
                var next = animator.GetNextAnimatorStateInfo(0);
                string role = match == null ? "editor" : ship?.isServer == true ? "host" : "client";
                string record = $"key={module.SaveKey} go={animator.gameObject.name} match={match?.CurrentGameState} ship={ship?.Ship?.ShipNameNoPrefix} role={role} "
                    + $"warp={ship?.WarpMode} departing={ship?.WarpDeparting} in={driver.activateWarpingInState} out={driver.activateWarpingOutState} anyWarp={driver.activateWarpState} "
                    + $"active={driver.active} bool={animator.GetBool("OpenControl")} state={StateName(state)} next={StateName(next)} effective={animator.isActiveAndEnabled}";
                int id = animator.GetInstanceID();
                if (samples.TryGetValue(id, out string previous) && previous == record)
                    continue;
                samples[id] = record;
                Debug.Log($"[BurnInProbe] mode={mode} t={Time.realtimeSinceStartup - sceneStart:F2} frame={Time.frameCount} id={id} {record}");
            }
        }
    }

    private static string StateName(AnimatorStateInfo state)
    {
        if (state.IsTag("IsClosed")) return "closed";
        if (state.IsTag("IsOpen")) return "open";
        if (state.IsName("Base Layer.opening")) return "opening";
        if (state.IsName("Base Layer.closing")) return "closing";
        return "-";
    }
}
#endif
