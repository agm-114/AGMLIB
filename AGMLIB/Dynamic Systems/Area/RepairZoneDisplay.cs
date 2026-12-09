// RepairZoneDisplay.cs - draws a RepairZone on the map like a jamming bubble.
// Client-only and purely visual: it is NOT an ActiveEWarEffect, so sensors, EWar,
// home-on-jam seekers etc. never see it. Nothing is networked; each player's machine
// builds its own copy from values it already knows. Does nothing on a dedicated server.
//
// Mirrors Game.EWar.ActiveEWarEffect.CreateDisplayArea (omnidirectional case):
//   _areaDisplay.mesh = _omnidirectionalSphereMesh;  scale = range * 2;
//   _areaRenderer.material.SetFloat("_MaxLength", range);
//   shown only if owner IsOnLocalPlayerTeam or local player IsSpectator.
//
// Put it next to RepairZone (same GameObject). References: Nebulous.dll, Mirror.dll,
// UnityEngine.CoreModule.dll

#nullable enable

using System;
using System.Reflection;
using Game;
using Game.EWar;
using Game.Units;
using Mirror;
using UnityEngine;
using Utility;
using Object = UnityEngine.Object;

namespace AGMLIB.Dynamic_Systems.Area
{
    public class RepairZoneDisplay : MonoBehaviour
    {
        public RepairZone? Zone;

        [Tooltip("Bubble colour (the jamming shader's EffectColor). Can be changed while the game runs.")]
        public Color AreaColor = new Color(0.25f, 1f, 0.35f, 1f);

        [Tooltip("Same rule as jamming areas: only the owner's team and spectators see it.")]
        public bool HideFromEnemies = true;

        [Tooltip("Which jammer prefab to borrow the bubble look from. CommsJamming is what AGMLIB uses.")]
        public EWarPrefabCollection.EwarType BorrowFrom = EWarPrefabCollection.EwarType.CommsJamming;

        private const string JammingShaderName = "Shader Graphs/Jamming_Area";
        private static readonly int ColorId = Shader.PropertyToID("Color_67F96457"); // "EffectColor"
        private static readonly int MaxLengthId = Shader.PropertyToID("_MaxLength");

        private GameObject? _display;
        private Renderer? _renderer;
        private MaterialPropertyBlock? _block;
        private float _appliedRadius = -1f;
        private Color _appliedColor;
        private bool _failed;

        private void Start()
        {
            if ((Object)(object)Zone == (Object)null)
            {
                Zone = GetComponent<RepairZone>();
            }
        }

        private void LateUpdate()
        {
            if (!NetworkClient.active || _failed || (Object)(object)Zone == (Object)null)
            {
                return;
            }

            bool show = Zone.IsActive && VisibleToLocalPlayer();
            if (show && (Object)(object)_display == (Object)null)
            {
                Build();
            }
            if ((Object)(object)_display == (Object)null)
            {
                return;
            }

            if (_display.activeSelf != show)
            {
                _display.SetActive(show);
            }
            if (!show)
            {
                return;
            }

            // Not parented (parenting would inherit the ship's scale), so follow manually.
            Transform zt = Zone.transform;
            _display.transform.SetPositionAndRotation(zt.position, zt.rotation);

            float radius = Zone.Radius;
            if (radius != _appliedRadius || AreaColor != _appliedColor)
            {
                // Vanilla: sphere mesh is 1 unit across, scaled to range * 2.
                _display.transform.localScale = new Vector3(radius, radius, radius) * 2f;
                ApplyMaterialProps(radius);
                _appliedRadius = radius;
                _appliedColor = AreaColor;
            }
        }

        private void OnDisable()
        {
            if ((Object)(object)_display != (Object)null)
            {
                _display.SetActive(false);
            }
        }

        private void OnDestroy()
        {
            if ((Object)(object)_display != (Object)null)
            {
                Destroy(_display);
            }
        }

        // ---------- visibility (same rule as ActiveEWarEffect.CreateDisplayArea) ----------

        private bool VisibleToLocalPlayer()
        {
            if (!HideFromEnemies)
            {
                return true;
            }
            ShipController? owner = Zone!.OwnController;
            if ((Object)(object)owner == (Object)null || owner.OwnedBy == null)
            {
                return false;
            }
            if (owner.OwnedBy.IsOnLocalPlayerTeam)
            {
                return true;
            }
            SkirmishGameManager gm = SkirmishGameManager.Instance;
            return (Object)(object)gm != (Object)null && gm.LocalPlayer != null && gm.LocalPlayer.IsSpectator;
        }

        // ---------- building the visual ----------

        private void Build()
        {
            _block = new MaterialPropertyBlock();
            _display = BuildFromEwarPrefab() ?? BuildFallbackSphere();
            if ((Object)(object)_display == (Object)null)
            {
                Debug.LogWarning("[RepairZoneDisplay] Could not find the jamming area look; zone will not be drawn.");
                _failed = true;
                return;
            }
            _appliedRadius = -1f; // force scale + material props on next LateUpdate
        }

        private void ApplyMaterialProps(float radius)
        {
            if ((Object)(object)_renderer == (Object)null || _block == null)
            {
                return;
            }
            _renderer.GetPropertyBlock(_block);
            _block.SetColor(ColorId, AreaColor);
            _block.SetFloat(MaxLengthId, radius);
            _renderer.SetPropertyBlock(_block);
        }

        // Copy only the sphere mesh, material and layer the jammer uses for its area
        // (never instantiate the prefab itself: it carries the network/EWar components).
        private GameObject? BuildFromEwarPrefab()
        {
            EWarPrefabCollection collection = SingletonMonobehaviour<EWarPrefabCollection>.Instance;
            if ((Object)(object)collection == (Object)null)
            {
                return null;
            }
            Component prefab = collection.GetPrefab(BorrowFrom);
            if ((Object)(object)prefab == (Object)null)
            {
                return null;
            }
            ActiveEWarEffect effect = prefab.GetComponentInChildren<ActiveEWarEffect>(true);
            if ((Object)(object)effect == (Object)null)
            {
                return null;
            }

            Mesh? sphere = GetPrivateField<Mesh>(effect, "_omnidirectionalSphereMesh");
            MeshFilter? areaFilter = GetPrivateField<MeshFilter>(effect, "_areaDisplay");
            Renderer? areaRenderer = GetPrivateField<Renderer>(effect, "_areaRenderer");
            if ((Object)(object)areaRenderer == (Object)null && (Object)(object)areaFilter != (Object)null)
            {
                areaRenderer = areaFilter.GetComponent<Renderer>();
            }
            if ((Object)(object)sphere == (Object)null || (Object)(object)areaRenderer == (Object)null)
            {
                Debug.LogWarning($"[RepairZoneDisplay] EWar prefab fields not found (mesh={(Object)(object)sphere != (Object)null}, renderer={(Object)(object)areaRenderer != (Object)null}); using fallback.");
                return null;
            }

            GameObject go = new GameObject("RepairZoneDisplay");
            go.layer = ((Component)areaRenderer).gameObject.layer;
            go.AddComponent<MeshFilter>().sharedMesh = sphere;
            MeshRenderer r = go.AddComponent<MeshRenderer>();
            r.sharedMaterials = areaRenderer.sharedMaterials;
            r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            r.receiveShadows = false;
            _renderer = r;
            return go;
        }

        // Fallback: Unity sphere (also 1 unit across) + the game's jamming-area shader by name.
        private GameObject? BuildFallbackSphere()
        {
            Shader shader = Shader.Find(JammingShaderName);
            if ((Object)(object)shader == (Object)null)
            {
                return null;
            }
            GameObject go = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            go.name = "RepairZoneDisplay";
            Object.Destroy(go.GetComponent<Collider>()); // must not interfere with physics or OverlapSphere
            MeshRenderer r = go.GetComponent<MeshRenderer>();
            r.sharedMaterial = new Material(shader);
            r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            r.receiveShadows = false;
            _renderer = r;
            Debug.Log("[RepairZoneDisplay] Using fallback sphere (layer not matched to the game's map layer).");
            return go;
        }

        private static T? GetPrivateField<T>(object instance, string name) where T : class
        {
            for (Type? t = instance.GetType(); t != null; t = t.BaseType)
            {
                FieldInfo? field = t.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly);
                if (field != null)
                {
                    return field.GetValue(instance) as T;
                }
            }
            return null;
        }
    }
}
