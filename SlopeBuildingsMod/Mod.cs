using Colossal.Logging;
using Game;
using Game.Modding;
using Game.Simulation;

namespace SlopeBuildings
{
    /// <summary>
    /// Mod entry point. Registers the gameplay systems that implement
    /// mountain-slope building placement and the coastal promenade.
    /// </summary>
    public class Mod : IMod
    {
        private MountainPlacementSystem m_PlacementSystem;
        private SlopeVisualPreparationSystem m_VisualSystem;
        private SlopeAccessHeightGuard m_AccessGuard;
        public static ILog log = LogManager
            .GetLogger($"{nameof(SlopeBuildings)}.{nameof(Mod)}")
            .SetShowsErrorsInUI(false);

        public void OnLoad(UpdateSystem updateSystem)
        {
            log.Info("Slope Buildings loading: grade15/frontage-guard (2026-10-09).");
            updateSystem.UpdateBefore<ZonedSlopeElevationSystem, Game.Tools.GenerateObjectsSystem>(SystemUpdatePhase.Modification1);

            // GenerateObjects' ECB plays back after Modification1. Validation
            // clears Error at ModificationEndBarrier. Run after that playback,
            // immediately before TerrainSystem, and again before tool input.
            updateSystem.UpdateAt<MountainPlacementSystem>(SystemUpdatePhase.PreTool);
            // The guard + visual preparation chain must also precede batch
            // allocation, which itself precedes TerrainSystem in this phase.
            updateSystem.UpdateBefore<MountainPlacementSystem, Game.Rendering.RequiredBatchesSystem>(SystemUpdatePhase.ModificationEnd);
            updateSystem.UpdateAfter<SlopeLotFlattenGuardSystem, MountainPlacementSystem>(SystemUpdatePhase.ModificationEnd);
            // Permanent zoned construction bypasses ObjectToolSystem/Temp.
            // Both paths must tag their instances before the shared lot guard.
            updateSystem.UpdateBefore<ZonedSlopeProtectionSystem, SlopeLotFlattenGuardSystem>(SystemUpdatePhase.ModificationEnd);
            updateSystem.UpdateAfter<ZonedTerrainAuditSystem, SlopeLotFlattenGuardSystem>(SystemUpdatePhase.ModificationEnd);
            updateSystem.UpdateAfter<SlopeGradeSystem, SlopeLotFlattenGuardSystem>(SystemUpdatePhase.ModificationEnd);
            updateSystem.UpdateAfter<SlopeLifecycleDiagnostics, SlopeGradeSystem>(SystemUpdatePhase.ModificationEnd);
            updateSystem.UpdateAfter<SlopeVisualPreparationSystem, SlopeGradeSystem>(SystemUpdatePhase.ModificationEnd);
            updateSystem.UpdateBefore<SlopeVisualRenderSystem, Game.Rendering.RelativeObjectSystem>(SystemUpdatePhase.Rendering);
            // TerrainSystem gathers draw inputs in ModificationEnd. The actual
            // heightmap command buffer executes later, in PreCulling.
            updateSystem.UpdateAfter<ZonedTerrainPostAuditSystem, Game.Rendering.TerrainRenderSystem>(SystemUpdatePhase.PreCulling);
            m_PlacementSystem = updateSystem.World
                .GetOrCreateSystemManaged<MountainPlacementSystem>();
            m_VisualSystem = updateSystem.World.GetOrCreateSystemManaged<SlopeVisualPreparationSystem>();

            updateSystem.UpdateBefore<SlopeAccessHeightGuard, GroundHeightSystem>(SystemUpdatePhase.Modification2);
            updateSystem.UpdateAfter<SlopeAccessHeightRelease, GroundHeightSystem>(SystemUpdatePhase.Modification2);
            m_AccessGuard = updateSystem.World.GetOrCreateSystemManaged<SlopeAccessHeightGuard>();

            // Creates the coastal promenade terrace + local terrain infill for
            // newly placed buildings that are close to a shoreline.
            updateSystem.UpdateAt<CoastalPromenadeSystem>(
                SystemUpdatePhase.Modification2
            );
        }

        public void OnDispose()
        {
            m_PlacementSystem?.ReleasePlacementBlock();
            m_VisualSystem?.ReleaseVisuals();
            m_AccessGuard?.ReleasePins();
            log.Info("Slope Buildings disposed.");
        }
    }
}




