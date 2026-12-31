using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

namespace SlopeBuildings
{
    /// <summary>
    /// Applies the local terrain infill under a planned promenade.
    ///
    /// Uses the vanilla terraforming entry point
    /// TerrainSystem.ApplyBrush(TerraformingType, Bounds2, Brush, Texture),
    /// which is the same public method the terrain tool uses. Fills are
    /// applied in small, converging steps so the terrain blends smoothly and
    /// never produces cliffs or giant plateaus.
    /// </summary>
    public sealed class PromenadeTerrainFill
    {
        /// <summary>One level patch along the promenade.</summary>
        public struct FillPatch
        {
            public float2 Position;
            public float DeckHeight;

            /// <summary>Terrain height when the patch was planned.</summary>
            public float StartHeight;

            /// <summary>Missing fill when the patch was planned.</summary>
            public float InitialDelta;

            public float BrushSize;

            /// <summary>One diagnostic sample line already logged.</summary>
            public bool Diagnosed;

            /// <summary>
            /// True when the patch would need more than MaxAutofillHeight of
            /// fill; rejected patches are never touched by the brush.
            /// </summary>
            public bool Rejected;

            /// <summary>BEFORE/TARGET/AFTER probe already logged.</summary>
            public bool Probed;
        }

        private TerrainSystem m_TerrainSystem;
        private Entity m_BrushEntity;
        private Texture m_BrushTexture;
        private float m_ToolStrength = 1f;
        private bool m_Initialized;
        private bool m_Available;

        /// <summary>Height difference still left to converge, metres.</summary>
        public float TotalRemaining;

        /// <summary>Requested rise applied by the last ApplyStep call.</summary>
        public float MeasuredChange;

        public bool Available => m_Available;

        public void Initialize(World world)
        {
            m_TerrainSystem = world.GetOrCreateSystemManaged<TerrainSystem>();
        }

        /// <summary>
        /// Finds a vanilla terraforming brush entity (any entity carrying
        /// TerraformingBrushData) plus a brush texture for the ApplyBrush
        /// call. Logged once; safely degrades to "no fill".
        /// </summary>
        public bool TrySetup(EntityManager entityManager)
        {
            if (m_Initialized)
                return m_Available;

            m_Initialized = true;

            EntityQuery brushQuery = entityManager.CreateEntityQuery(
                ComponentType.ReadOnly<TerraformingBrushData>());

            NativeArray<Entity> brushes =
                brushQuery.ToEntityArray(Unity.Collections.Allocator.Temp);
            try
            {
                if (brushes.Length == 0)
                {
                    Mod.log.Info(
                        "Promenade terrain fill disabled: no vanilla " +
                        "terraforming brush prefab found.");
                    m_Available = false;
                    return false;
                }

                m_BrushEntity = brushes[0];
                m_ToolStrength = entityManager
                    .GetComponentData<TerraformingBrushData>(m_BrushEntity)
                    .m_ToolStrength;

                // The game's ApplyBrush reads TerraformingBrushData from the
                // brush.m_Tool ENTITY (see ApplyBrush IL: it looks up
                // TerraformingBrushData on brush.m_Tool). A placed instance
                // brush has ~zero tool strength while prefab brushes carry
                // the real strength; prefer the strongest candidate so the
                // fill is not silently throttled to millimetres.
                for (int i = 1; i < brushes.Length; i++)
                {
                    float s = entityManager
                        .GetComponentData<TerraformingBrushData>(brushes[i])
                        .m_ToolStrength;

                    if (s > m_ToolStrength)
                    {
                        m_ToolStrength = s;
                        m_BrushEntity = brushes[i];
                    }
                }

                m_ToolStrength = math.max(m_ToolStrength, 0.05f);

                Mod.log.Info(
                    "Promenade terrain fill brush: " +
                    $"{brushes.Length} brush entities, using " +
                    $"{m_BrushEntity.Index}:{m_BrushEntity.Version}, " +
                    $"toolStrength {m_ToolStrength:F3}.");
            }
            finally
            {
                brushes.Dispose();
            }

            m_BrushTexture = FindBrushTexture();
            m_Available = true;

            Mod.log.Info(
                "Promenade terrain fill ready (vanilla Level brush, " +
                $"texture {(m_BrushTexture != null ? "loaded" : "none")}).");
            return true;
        }

        /// <summary>
        /// Looks for a BrushPrefab texture through the PrefabSystem's prefab
        /// list. The list getter is internal in Game.dll, so reflection is
        /// used in a read-only fashion; failure simply means no texture.
        /// </summary>
        private static Texture FindBrushTexture()
        {
            try
            {
                PrefabSystem prefabSystem =
                    World.DefaultGameObjectInjectionWorld
                        .GetOrCreateSystemManaged<PrefabSystem>();

                var prop = typeof(PrefabSystem).GetProperty(
                    "prefabs",
                    System.Reflection.BindingFlags.Instance
                    | System.Reflection.BindingFlags.NonPublic
                    | System.Reflection.BindingFlags.Public);

                if (prop == null)
                    return null;

                var prefabs = prop.GetValue(prefabSystem)
                    as System.Collections.Generic.IEnumerable<PrefabBase>;

                if (prefabs == null)
                    return null;

                foreach (PrefabBase prefab in prefabs)
                {
                    if (prefab is BrushPrefab brushPrefab
                        && brushPrefab.m_Texture != null)
                        return brushPrefab.m_Texture;
                }
            }
            catch (System.Exception exception)
            {
                Mod.log.Warn(
                    $"PromenadeTerrainFill: brush texture lookup failed: " +
                    $"{exception.Message}");
            }

            return null;
        }

        /// <summary>
        /// Applies one converging step for every patch. Level-brushes the
        /// terrain towards the deck height; only patches that still need
        /// fill are touched. Terrain is only ever RAISED (never cut), and
        /// returns true while any patch still needs more steps.
        /// </summary>
        public bool ApplyStep(FillPatch[] patches)
        {
            if (!m_Available)
                return false;

            TerrainHeightData heightData = m_TerrainSystem.GetHeightData(false);
            if (!heightData.isCreated)
                return false;

            TotalRemaining = 0f;
            MeasuredChange = 0f;
            bool anyActive = false;

            // Engine behaviour (confirmed via IL of TerrainSystem.ApplyToTerrain):
            // per-call height change = clamp(unscaledDeltaTime, 0.05, 1.0)
            //   * min(remap(Brush.m_Strength), 0.002)
            //   * GetTerrainAdjustmentSpeed(Level) = 2000
            // => ~0.2 m per call, INDEPENDENT of the strength we pass. So we
            // send a plain mid-range strength and simply call repeatedly;
            // convergence is bounded by SlopeSettings.AutofillSteps.
            for (int i = 0; i < patches.Length; i++)
            {
                FillPatch patch = patches[i];

                if (!MountainTerrainAnalyzer.TryGetTerrainHeight(
                        heightData,
                        new float3(patch.Position.x, patch.DeckHeight, patch.Position.y),
                        out float terrainNow))
                    continue;

                float delta = patch.DeckHeight - terrainNow;

                // HARD LIMIT: never raise more than MaxAutofillHeight (2.5 m).
                // A segment that would need more is REJECTED outright — no
                // giant fill, no terrain wall, no extra calls to compensate.
                if (!patch.Rejected && delta > SlopeSettings.MaxAutofillHeight)
                {
                    patch.Rejected = true;
                    patches[i] = patch;
                    Mod.log.Info(
                        "Promenade fill REJECTED: " +
                        $"{delta:F2}m needed exceeds max " +
                        $"{SlopeSettings.MaxAutofillHeight:F1}m at " +
                        $"({patch.Position.x:F1},{patch.Position.y:F1}).");
                    continue;
                }

                if (patch.Rejected)
                    continue;

                // Raise-only accounting: already-high ground is finished, NOT
                // a failure. The old code summed |delta|, inflating
                // "remaining" into the 7-27m range from the logs.
                if (delta > 0f)
                    TotalRemaining += delta;

                // Converged (or terrain already high enough): leave alone.
                if (delta < SlopeSettings.PerStepFillMeters)
                    continue;

                anyActive = true;

                float size = math.min(
                    patch.BrushSize,
                    SlopeSettings.MaxAutofillWidth);

                // The Level brush pulls terrain towards brush.m_Target.y.
                float3 brushPos = new float3(
                    patch.Position.x, terrainNow, patch.Position.y);
                float3 targetPos = new float3(
                    patch.Position.x, patch.DeckHeight, patch.Position.y);

                // Vanilla-like strength; the engine remaps/caps it internally,
                // so no compensation formula is needed (see IL note above).
                float strength = 0.25f;

                Brush brush = new Brush
                {
                    m_Tool = m_BrushEntity,
                    m_Position = brushPos,
                    m_Target = targetPos,
                    m_Start = targetPos,
                    m_Angle = 0f,
                    m_Size = size,
                    m_Strength = strength,
                    m_Opacity = 1f,
                };

                float2 half = new float2(size * 0.5f, size * 0.5f);
                var area = new Colossal.Mathematics.Bounds2
                {
                    min = patch.Position - half,
                    max = patch.Position + half,
                };

                // One diagnostic sample per segment per site (not per frame):
                // target/current/position/bounds/delta BEFORE the brush,
                // plus the AFTER check on the next refresh (VerifyStep).
                if (!patch.Diagnosed)
                {
                    patch.Diagnosed = true;
                    patches[i] = patch;

                    Mod.log.Info(
                        "Promenade fill sample: target " +
                        $"{patch.DeckHeight:F2}m, current {terrainNow:F2}m, " +
                        $"pos ({patch.Position.x:F1},{patch.Position.y:F1}), " +
                        $"bounds [({area.min.x:F1},{area.min.y:F1})-" +
                        $"({area.max.x:F1},{area.max.y:F1})], " +
                        $"delta +{delta:F2}m, strength {strength:F2}, " +
                        $"toolStrength {m_ToolStrength:F2}, " +
                        $"texture {(m_BrushTexture != null ? "yes" : "none")}.");
                }

                m_TerrainSystem.ApplyBrush(
                    TerraformingType.Level,
                    area,
                    brush,
                    m_BrushTexture);

                // Engine moves ~0.2 m per call (see IL note); account it.
                MeasuredChange += math.min(delta, 0.2f);
            }

            return anyActive;
        }

        /// <summary>
        /// Re-reads terrain under each patch from a FRESH height snapshot and
        /// returns the still-missing fill. Call after the GPU work had a
        /// frame to land. Returns positive-only missing fill; moved accumulates
        /// measured rise since planning (logged once per site by the system).
        /// </summary>
        public float VerifyStep(FillPatch[] patches, out float moved)
        {
            moved = 0f;

            TerrainHeightData fresh = m_TerrainSystem.GetHeightData(true);
            if (!fresh.isCreated)
                return TotalRemaining;

            float stillMissing = 0f;

            for (int j = 0; j < patches.Length; j++)
            {
                FillPatch patch = patches[j];

                if (!MountainTerrainAnalyzer.TryGetTerrainHeight(
                        fresh,
                        new float3(patch.Position.x, patch.DeckHeight, patch.Position.y),
                        out float terrainNow))
                    continue;

                float delta = patch.DeckHeight - terrainNow;
                if (delta > 0f)
                    stillMissing += delta;

                if (patch.StartHeight > -9000f
                    && delta < patch.InitialDelta - 0.02f)
                    moved += patch.InitialDelta - delta;

                // TERRAIN PROBE: one BEFORE/TARGET/AFTER line per patch,
                // measured from fresh height data after the brush had frames
                // to land. This is the runtime evidence that the fill really
                // moved terrain (not just "ApplyBrush called").
                if (patch.Diagnosed && !patch.Probed)
                {
                    patch.Probed = true;
                    patches[j] = patch;
                    Mod.log.Info(
                        "TERRAIN PROBE: " +
                        $"BEFORE {patch.StartHeight:F2}m, " +
                        $"TARGET {patch.DeckHeight:F2}m, " +
                        $"AFTER {terrainNow:F2}m, " +
                        $"ACTUAL CHANGE {terrainNow - patch.StartHeight:F2}m, " +
                        $"remaining {delta:F2}m, " +
                        $"pos ({patch.Position.x:F1},{patch.Position.y:F1})" +
                        (patch.Rejected ? ", REJECTED" : ""));
                }
            }

            return stillMissing;
        }
    }
}
