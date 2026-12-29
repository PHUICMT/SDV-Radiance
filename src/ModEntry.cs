using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Microsoft.Xna.Framework.Graphics;
using StardewModdingAPI;
using StardewModdingAPI.Events;
using StardewValley;

namespace SDVRadiance
{
    /// <summary>
    /// Entry point — the whole frame at a glance. Post-processes the world layer via
    /// SMAPI's RenderedWorld event, capturing the game's own active render target
    /// (never binding our own):
    /// <list type="bullet">
    /// <item><see cref="OnRenderingWorld"/> — pre-frame bakes (player silhouette, water sprite mask, reflection layers)</item>
    /// <item><see cref="OnRenderingStep"/> — inject sprite shadows into the game's sorted world batch</item>
    /// <item><see cref="OnRenderedWorld"/> — run the post-process effect chain (see RenderPipeline.Apply)</item>
    /// <item><see cref="OnUpdateTicked"/> — refresh the vanilla-shadow suppression gates</item>
    /// </list>
    /// Harmony patches live in <see cref="HarmonyPatcher"/>, console commands in
    /// <see cref="ConsoleCommands"/>, GMCM pages in <see cref="GmcmRegistration"/>.
    /// </summary>
    public sealed class ModEntry : Mod
    {
        private ModConfig _config = new();
        private Harmony? _harmony;
        private RenderPipeline? _pipeline;
        /// <summary>Frames left to trace the per-screen render pass for (radiance_screenwatch).
        /// Counts CALLS, not frames, so on a split screen sixty is thirty frames of two.</summary>
        internal static int ScreenWatchFrames;
        private ShadowRenderer? _shadows;
        private readonly CameraSmoother _camera = new();

        /// <summary>Mod version, for anything that has to record which build produced it (dumps).</summary>
        internal static string SVersion = "?";

        /// <summary>True only when the mod is on AND at least one implemented effect is switched on.</summary>
        private bool EffectsActive => _config.Enabled && !ZoomGuard.TooFarOut &&
            (_config.BloomEnabled || _config.ColorGradeEnabled || _config.GodRaysEnabled
             || _config.FogEnabled || _config.FogNightMist || _config.CloudShadowEnabled || _config.TiltShiftEnabled
             || _config.WaterEnabled || _config.WaterReflection || _config.WindowReflectionEnabled
             || _config.VignetteEnabled || _config.ChromaticAberrationEnabled
             || _config.LightingEnabled || _config.FloodLightingEnabled
             || _config.ParticlesEnabled || _config.WetWorldEnabled
             || ScreenEdgeDrops.WantedNow(_config)
             || _config.BlueLightFilter > 0.001f);

        /// <summary>Mods that draw daylight through windows themselves. Ours and theirs read the
        /// same thing (the game's own window light) and draw over the same floor, so both running
        /// at full strength means two beams and two patches of sun.</summary>
        private static readonly string[] WindowDrawingModIds = ["Esoterick.DynamicWindows"];

        /// <summary>
        /// Hand the VISIBLE half of window daylight to a mod that specialises in it, once, on the
        /// first launch where that mod is present.
        ///
        /// <para>
        /// Only the beam and the glass: the room's own light through a window is not something a
        /// mod drawing sprites over the picture can do, so that half stays on and the two end up
        /// complementing each other rather than competing. The choice is recorded so a player who
        /// turns the beam back on keeps it, instead of us overruling them at every launch.
        /// </para>
        /// </summary>
        private void StepAsideForWindowMods(IModHelper helper)
        {
            if (!string.IsNullOrEmpty(_config.WindowCompatAppliedFor))
                return;
            foreach (string id in WindowDrawingModIds)
            {
                if (!helper.ModRegistry.IsLoaded(id))
                    continue;
                _config.WindowCompatAppliedFor = id;
                if (_config.WindowBeamEnabled)
                {
                    _config.WindowBeamEnabled = false;
                    Monitor.Log($"{id} is installed and draws its own light through windows, so Radiance's "
                        + "window beam and lit glass are off to avoid drawing them twice. The room still lights up "
                        + "from the window. Turn 'Window beam and glass' back on in the config if you want ours instead.",
                        LogLevel.Info);
                }
                SettingsBackup.WriteConfig(helper, _config);
                return;
            }
        }

        /// <summary>
        /// A first install on a phone starts on the Low spec performance preset, and one on built-in
        /// graphics (see <see cref="GraphicsChip"/>) on Performance.
        /// </summary>
        /// <remarks>
        /// The defaults are a desktop's: the bounce-light grid, lamp shadow marches, object shadow
        /// bakes and god rays, at full size. A phone player reported under one frame a second on
        /// 2.3.0, which is the mod as it ships, not a setting they chose. Only a first install is
        /// touched (no config.json and no kept copy of one), so nobody's chosen settings change; the
        /// look presets, and every slider, are left as they ship. The console says what was done and
        /// where the other presets are.
        /// </remarks>
        private void StartPhonesLight(IModHelper helper)
        {
            if (!SettingsBackup.FreshInstall)
                return;
            // A first install starts on the grouped tuner; someone updating is asked in the tuner.
            _config.TunerLayout = RadianceTunerMenu.LayoutGrouped;
            // And is asked once what it wants from the mod (see OfferFirstRunGoal).
            _config.FirstRunGoal = RadianceTunerMenu.FirstRunGoalAsk;
            SettingsBackup.WriteConfig(helper, _config);
            if (Constants.TargetPlatform == GamePlatform.Android)
            {
                _config.ApplyPerfPreset(PerfPreset.LowSpec);
                _config.PowerSaver = true;
                SettingsBackup.WriteConfig(helper, _config);
                Monitor.Log("First start on a phone: the performance preset is set to Low spec, the lightest one, "
                    + "and the battery saver is on (half the frames while you stand still or have a menu open). "
                    + "Performance, Balanced and Quality are on the tuner's Performance tab if your phone can take more "
                    + "(config menu: SDV-Radiance, Hotkeys & diagnostics, Open the Radiance tuner).",
                    LogLevel.Info);
                return;
            }
            string graphicsName = Game1.graphics?.GraphicsDevice?.Adapter?.Description ?? "";
            if (!GraphicsChip.IsBuiltIn(graphicsName))
                return;
            _config.ApplyPerfPreset(PerfPreset.Performance);
            SettingsBackup.WriteConfig(helper, _config);
            Monitor.Log($"First start on built-in graphics ({graphicsName}): the performance preset is set to Performance, "
                + "which also lets the effects drop their resolution by themselves when the game cannot keep up. "
                + "Balanced and Quality are on the tuner's Performance tab (F6) if your machine can take more.",
                LogLevel.Info);
        }

        public override void Entry(IModHelper helper)
        {
            QuietFailures.Monitor = Monitor;
            LutCatalog.Initialise(helper.DirectoryPath);
            ModConfig.AuthorLook = helper.Data.ReadJsonFile<AuthorLookFile>("assets/author-look.json");
            ShareCode.ConfigFolder = helper.DirectoryPath;
            _config = SettingsBackup.Load(helper, Monitor);
            ApplyConfigMigrations(helper);
            _config.Clamp();
            StartPhonesLight(helper);
            StepAsideForWindowMods(helper);

            // Fashion Sense animates hair/accessory layers independently of the body frame, so
            // with it installed the player bake refreshes on a heartbeat even when the pose has
            // not changed. Without it, an unchanged pose is an unchanged silhouette and the
            // heartbeat is pure cost, so it only runs when this is true.
            ShadowRenderer.PlayerAccessoriesAnimate = helper.ModRegistry.IsLoaded("PeacefulEnd.FashionSense");

            SVersion = ModManifest.Version.ToString();
            HarmonyPatcher.ForceBufferDraw = EffectsActive;
            HarmonyPatcher.FreezeGameWater = _config.Enabled && _config.WaterEnabled;
            WaterDrawHook.Enabled = _config.Enabled && (_config.WaterEnabled || _config.WaterReflection);
            // Also read by the window reflection, for glass on art a location draws for itself (the bus).
            LocationDrawHook.Enabled = WaterDrawHook.Enabled || (_config.Enabled && _config.WindowReflectionEnabled);

            helper.Events.GameLoop.GameLaunched += OnGameLaunched;
            helper.Events.GameLoop.UpdateTicked += OnUpdateTicked;
            helper.Events.Input.ButtonsChanged += OnButtonsChanged;
            helper.Events.Display.Rendering += OnRendering;
            helper.Events.Display.RenderingWorld += OnRenderingWorld;
            helper.Events.Display.RenderedWorld += OnRenderedWorld;
            helper.Events.Display.Rendered += (_, _) => PowerSaver.NoteDrawn();
            helper.Events.Input.ButtonPressed += (_, _) => PowerSaver.NoteInput();
            helper.Events.Display.RenderingStep += OnRenderingStep;
            helper.Events.Display.RenderedStep += OnRenderedStep;
            helper.Events.Display.MenuChanged += (_, e) =>
            {
                if (e.OldMenu is RadianceTunerMenu tuner && e.NewMenu is not RadianceTunerMenu)
                    tuner.ClosedByTheGame();
            };
            // Over the UI, not under it: the readout has to stay visible while a menu is open,
            // because "it stutters when I open my inventory" is one of the things it is for.
            helper.Events.Display.RenderedHud += (_, e) =>
            {
                PerfHud.Draw(e.SpriteBatch);
                // Last hook of the frame, which is where the device's own counters are worth
                // reading: they are cleared in Present and count up until then.
                FrameCost.NoteDeviceMetrics(e.SpriteBatch.GraphicsDevice);
            };

            // Surface grids are inferred per location and cached for the visit. A save load means
            // a whole new world, and placing/removing a farm building changes a map in place.
            helper.Events.GameLoop.SaveLoaded += (_, _) => SurfaceMap.Clear();
            // Held sheet pixels describe art that is loaded for THIS save. Leaving the save
            // unloads the textures they were read from, so the answers stop meaning anything.
            helper.Events.GameLoop.ReturnedToTitle += (_, _) =>
            {
                SheetPixels.Forget();
                _pipeline?.ForgetScansOfTheLastSave();
            };
            // The draw hook's sticky sets are per location now and outlive a warp (see
            // WaterDrawHook); a new day is where they start over, as one set used to on every warp.
            // A cost measurement the player started from the menu is kept, so the tags beside the
            // switches survive closing the game.
            RenderPipeline.EffectCostFinished = (costs, where) =>
            {
                _config.MeasuredEffectCost = costs.ToDictionary(pair => pair.Key, pair => (float)Math.Round(pair.Value, 3));
                _config.MeasuredEffectCostWhere = where;
                SettingsBackup.WriteConfig(Helper, _config);
            };
            helper.Events.GameLoop.DayStarted += (_, _) =>
            {
                WaterDrawHook.ForgetAll();
                MapTileNeighbours.ForgetMapAnswers();
                Determinism.RestartShaderClock();
                // A building finishing is not a change to the building LIST: Robin hands back the
                // same object with its days counted down, so nothing below fires and the grid
                // would keep yesterday's answer about it. That matters now the grid leaves a
                // building site alone: without this, the morning a building is finished it would
                // have no walls in our map until something else happened to rebuild it.
                StardewValley.Utility.ForEachLocation(place =>
                {
                    if (place.buildings.Count > 0)
                        SurfaceMap.Invalidate(place);
                    return true;
                });
            };
            helper.Events.World.TerrainFeatureListChanged += (_, e) =>
            {
                if (!WaterPaths.Changed(e))
                    return;
                RenderPipeline.MaskEpoch++;
                RenderPipeline.MaskEpochReason = "a water path was laid or lifted";
            };
            helper.Events.World.BuildingListChanged += (_, e) =>
            {
                SurfaceMap.Invalidate(e.Location);
                // Fish-pond water lives in the mask now — a pond placed/moved/removed must
                // show up on the next frame, not on the 10 s safety refresh.
                RenderPipeline.MaskEpoch++;
                RenderPipeline.MaskEpochReason = "a building was added or removed";
            };
            // A map re-patched in place (Content Patcher seasonal/conditional edits reload the
            // live location's map) can move the water itself, so the cached surface grids have to
            // go. That part is cheap: a grid is rebuilt when its location is next entered.
            //
            // Throwing away the WATER MASK is not cheap, and it used to happen here for ANY
            // Maps/* asset, whether or not it had anything to do with where the player was
            // standing. On a modded install that is a steady drip of invalidations from maps the
            // player is nowhere near - Maps/Pathoschild.CentralStation reloading while the player
            // sits indoors was the one that gave this away - and every one of them rebuilt the
            // surface from scratch under a player who had not moved. That is a flash of water with
            // no cause the player could ever point at, which is what the report says it looks like.
            //
            // The mask only ever holds the CURRENT location, and changing location rebuilds it
            // regardless, so the only reload that can invalidate it is a reload of the map the
            // player is standing on.
            // The horse's painted shadow, taken out of its sheet while shadows start at the feet.
            HorseArtShadow.Install(helper);
            helper.Events.Content.AssetsInvalidated += (_, e) =>
            {
                ArtReloads.NoteInvalidated(e.Names);
                string? here = Game1.currentLocation?.mapPath?.Value?.Replace('\\', '/');
                bool anyMap = false;
                foreach (var name in e.Names)
                {
                    if (!name.Name.StartsWith("Maps/", StringComparison.OrdinalIgnoreCase)
                        && !name.Name.StartsWith("Maps\\", StringComparison.OrdinalIgnoreCase))
                        continue;
                    anyMap = true;
                    // Every Maps/* name is checked, not just the first: a single invalidation can
                    // carry a batch, and the player's own map is not always at the front of it.
                    if (here != null && string.Equals(here, name.Name.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase))
                    {
                        RenderPipeline.MaskEpoch++;
                        RenderPipeline.MaskEpochReason = "a mod reloaded the map you are standing on (" + name.Name + ")";
                        // The water the old map drew is no evidence about the new one.
                        WaterDrawHook.Forget(Game1.currentLocation);
                        break;
                    }
                }
                if (anyMap)
                    // A map or a tilesheet reloaded may be other art at the same cells.
                    MapTileNeighbours.ForgetMapAnswers();
                if (anyMap)
                    SurfaceMap.InvalidateAffectedBy(System.Linq.Enumerable.Select(e.Names, n => n.Name));
                // A label's verdict is an answer about ART, and this is the event that says the
                // art may have been swapped - but only for the sheets actually named. It used to
                // throw away every verdict whatever had reloaded, which moved the label version,
                // which rebuilt three whole-map scans: a mod invalidating a data asset on a timer
                // therefore cost 30 ms every few seconds in town for nothing at all.
                LabelStore.Instance?.ForgetArtVerdictsFor(
                    System.Linq.Enumerable.Select(e.Names, n => n.Name));
                // Content Patcher reloads an asset exactly when one of its patches on it starts or
                // stops applying, so the reload is also when "which pack paints this tile" can
                // have changed its answer.
                ContentPatcherArtOwners.Forget(System.Linq.Enumerable.Select(e.Names, n => n.Name));
                // The relief pass's list of the map's sheets holds the textures themselves, so a
                // reloaded sheet has to be fetched again. Only the sheets named.
                _pipeline?.ForgetTileSheetListsDrawnFrom(System.Linq.Enumerable.Select(e.Names, n => n.Name));
            };

            SurfaceMap.DiagnosticMonitor = Monitor;
            ContentPatcherArtOwners.Initialise(helper, Monitor);
            MapDump.BridgeMonitor = Monitor;
            MapDump.BridgeHelper = helper;
            ConsoleCommands.RegisterAll(helper, Monitor, () => _config, () => _pipeline, ToggleTuner);

            _harmony = new Harmony(ModManifest.UniqueID);
            PrecipitationSystem.LiveConfig = () => _config;
            HarmonyPatcher.InstallAll(_harmony, Monitor);
            MapScreenshotEffects.Install(_harmony, Monitor, () => _pipeline, () => _config);
            ArtReloads.Install(_harmony, Monitor);
            SettingsLog.Install(helper, Monitor, () => _config);

            Monitor.Log("SDV-Radiance loaded (world post-processing via RenderedWorld).", LogLevel.Info);
            PlatformReport.WriteOnce(Monitor, Game1.graphics?.GraphicsDevice);

            // Local dev harness: src/DevMenu.local.cs is git-excluded, so it only exists on the
            // author's machine; it additionally requires a dev.local.flag file in the mod folder.
            // Reflection keeps this call harmless when neither is present (i.e. every release).
            if (System.IO.File.Exists(System.IO.Path.Combine(helper.DirectoryPath, "dev.local.flag")))
                Type.GetType("SDVRadiance.DevMenuLoader")
                    ?.GetMethod("Init")
                    ?.Invoke(null, [helper, Monitor, (() => _config)]);
        }

        /// <summary>One-time config fixes for users upgrading from older versions.</summary>
        private void ApplyConfigMigrations(IModHelper helper)
        {
            // 1.3.1: god rays off. Changing the DEFAULT only reaches new installs — everyone
            // already playing has GodRaysEnabled written in their config.json, which is exactly
            // the group reporting blown-out white sprites. So switch it off once, record that we
            // did, and never touch their choice again.
            if (_config.ConfigVersion < 1)
            {
                _config.ConfigVersion = 1;
                if (_config.GodRaysEnabled)
                {
                    _config.GodRaysEnabled = false;
                    Monitor.Log("God rays switched off: the effect treats bright surfaces as light sources, so pale sprites blow out. "
                                   + "It is being rebuilt for 1.4.0 — re-enable it in the config or with F6 if you want it back.", LogLevel.Info);
                }
                SettingsBackup.WriteConfig(helper, _config);
            }
            // 1.7.0: the lamp shafts were rebuilt from the occluder mask. Their strength dial meant
            // an additive gain before and a share of the tuned look now, so a kept 0.15 would draw
            // shafts nobody can see if they are switched on: reset it once. The switch itself is
            // left as the player had it. The per-light shadow was rebuilt too (it thins with the
            // pool now, and cuts into the game's own glow), and its old default of 0.7 reads as
            // barely there in the new formula: a kept 0.7 gets the new default once.
            if (_config.ConfigVersion < 2)
            {
                _config.ConfigVersion = 2;
                _config.GodRaysIntensity = 1.0f;
                if (Math.Abs(_config.FloodShadowStrength - 0.7f) < 0.001f)
                    _config.FloodShadowStrength = 1.0f;
                SettingsBackup.WriteConfig(helper, _config);
            }
            // 1.7.5: presets stopped lowering the render scale. A player who picked Balanced or
            // Performance before has the old value written in their config, and it is the value
            // behind the blurry-world reports, so the exact number the preset used to write is
            // put back to full size once. A number the player set by hand is not the preset's
            // number and is left alone.
            if (_config.ConfigVersion < 3)
            {
                _config.ConfigVersion = 3;
                bool balancedScale = _config.ActivePerfPreset == PerfPreset.Balanced && Math.Abs(_config.RenderScale - 0.75f) < 0.001f;
                bool halvedScale = (_config.ActivePerfPreset == PerfPreset.Performance || _config.ActivePerfPreset == PerfPreset.LowSpec)
                    && Math.Abs(_config.RenderScale - 0.5f) < 0.001f;
                if (balancedScale || halvedScale)
                {
                    _config.RenderScale = 1f;
                    _config.RenderScaleAuto = false;
                    Monitor.Log("Effect resolution set back to full size: the performance presets no longer lower it, because the "
                                   + "round trip softened every sprite. The slider on the Performance page still sets it if you want the trade.", LogLevel.Info);
                }
                SettingsBackup.WriteConfig(helper, _config);
            }
            // 1.7.5: the one smoothing dial became one per art family. The value the player had is
            // what every family starts from, so nothing looks different until a dial is moved.
            if (_config.ConfigVersion < 4)
            {
                _config.ConfigVersion = 4;
                float single = Math.Clamp(_config.SheetUpscaleSmoothness, 0f, 1f);
                _config.SheetUpscaleSmoothnessWorld = single;
                _config.SheetUpscaleSmoothnessCharacters = single;
                _config.SheetUpscaleSmoothnessPortraits = single;
                _config.SheetUpscaleSmoothnessItems = single;
                _config.SheetUpscaleSmoothnessInterface = single;
                SettingsBackup.WriteConfig(helper, _config);
            }
            // 2.2.0: MMPX became the rule Soft 4x is made with by default. A player who already
            // chose Soft 4x chose it with xBR, the only rule there was, and keeps it: the author's
            // instruction, so an update never changes a look somebody picked. Anyone else gets MMPX
            // the first time they choose Soft 4x.
            if (_config.ConfigVersion < 5)
            {
                _config.ConfigVersion = 5;
                if (_config.SheetUpscaleStyle == SheetSmoothingStyle.Soft4x)
                    _config.SheetUpscaleSoftKernel = SoftSmoothingKernel.Xbr;
                SettingsBackup.WriteConfig(helper, _config);
            }
        }

        private RenderPipeline Pipeline
        {
            get
            {
                if (_pipeline == null)
                {
                    _pipeline = new RenderPipeline(Game1_GraphicsDevice, Monitor, Helper.DirectoryPath);
                    // The labels have to be able to ask what art is really on a tile before they
                    // hand out paint that was made for a different picture, and the pipeline is
                    // what already holds every tilesheet's pixels. Wired here rather than in the
                    // constructor so the store keeps working, unguarded, if the pipeline never
                    // starts at all.
                    LabelStore.ArtFingerprintReader = _pipeline.TryFingerprintTileArt;
                    LabelStore.SheetFingerprintReader = _pipeline.TryFingerprintSheetCell;
                }
                return _pipeline;
            }
        }

        private static GraphicsDevice Game1_GraphicsDevice =>
            Game1.graphics.GraphicsDevice;

        /// <summary>Apply the effect chain to the world layer after the game has drawn it.
        /// High priority so this runs before every other mod's RenderedWorld handler: what those
        /// draw is almost always an overlay meant to be read (a grid, a range highlight, a label),
        /// and a handler that ran before this one had its drawing captured into the frame and
        /// blurred, tinted and lit along with the world. Running first, the chain is finished by
        /// the time they draw, and their overlay lands on top of it as crisp as the HUD.</summary>
        [EventPriority(EventPriority.High)]
        private void OnRenderedWorld(object? sender, RenderedWorldEventArgs e)
        {
            // Answered here because here is where the world has finished drawing and the recorder's
            // list is closed. Before every early return below it, so it works with the effects off.
            SpriteDrawRecorder.AnswerPendingQuestion(Monitor);
            // Self-heal: keep the postfix in sync with live config. A pending capture holds the
            // buffer open too, because the vanilla half of a before/after pair is taken with the
            // whole stack off, and with no buffer bound there is nothing to read back.
            HarmonyPatcher.ForceBufferDraw = EffectsActive || RenderPipeline.DumpPending;
            // Only freeze the game's own water frame-cycle where we actually render ripple this
            // frame — otherwise decorative indoor water (with the effect turned off there) would
            // sit frozen instead of playing its normal vanilla animation.
            bool waterHere = RenderPipeline.WaterAllowedIn(Game1.currentLocation, _config);
            ZoomGuard.NoteChange(Monitor);
            bool modOn = _config.Enabled && !ZoomGuard.TooFarOut;
            HarmonyPatcher.FreezeGameWater = modOn && _config.WaterEnabled && waterHere;
            HarmonyPatcher.LampGlowFromBulb = modOn && _config.LampLightFromBulb;
            LocalSky.YieldToWeatherMods = modOn && _config.SunYieldsToWeatherMods;
            ShadowRenderer.LampLightFromBulb = modOn && _config.LampLightFromBulb;
            FloodLightmap.CarriedLightsLeftToTheGame = modOn && _config.CarriedLightsLikeTheGame;
            ShadowRenderer.FarmerFeetRaise = 4f * _config.ShadowPlayerFeetRaise;
            WaterDrawHook.Enabled = modOn && (_config.WaterEnabled || _config.WaterReflection);
            // Also read by the window reflection, for glass on art a location draws for itself (the bus).
            LocationDrawHook.Enabled = WaterDrawHook.Enabled || (modOn && _config.WindowReflectionEnabled);
            // SPLIT SCREEN TRACE (radiance_screenwatch). This handler runs once per SCREEN per
            // frame, and every expensive cache below it reuses its work while the camera has not
            // moved. With two cameras taking turns, each pass moves the origin the next pass is
            // about to test, so the reuse test can never pass and an async rebuild can never
            // land. Logged from here because here is the one place that knows which screen asked.
            bool watching = ScreenWatchFrames > 0;
            if (watching)
                ScreenWatchFrames--;
            if (HarmonyPatcher.StandingAside)
                return;
            if (!EffectsActive && !RenderPipeline.DumpPending)
            {
                if (watching)
                    Monitor.Log($"[screenwatch] screen={Context.ScreenId} SKIPPED (effects not active)", LogLevel.Info);
                return;
            }
            // Belt and braces: the pre-draw handler normally claims the screen, but it returns
            // early when the mod is switched off and a capture can still bring us here.
            Pipeline.BeginScreen(MapScreenshotEffects.ScreenId(Context.ScreenId));
            Pipeline.Apply(e.SpriteBatch, MapScreenshotEffects.ShotConfig ?? Pipeline.LookForThisFrame(_config));
            HarmonyPatcher.DrawHoistedMineFloorNumber(e.SpriteBatch);
            HarmonyPatcher.DrawHoistedCastMeter(e.SpriteBatch);
            HarmonyPatcher.DrawHoistedFishCaught(e.SpriteBatch);
            // Logged AFTER the pass so the frame size is this screen's, not the previous screen's.
            if (watching)
                Monitor.Log($"[screenwatch] screen={Context.ScreenId} location={Game1.currentLocation?.NameOrUniqueName} "
                    // The clock every time-driven curve reads. Split screen runs one Game1 per screen,
                    // so two screens can disagree about the fraction of the current ten minutes, and
                    // anything shared between them that is keyed on the sun (the object shadow bakes)
                    // is then asked for two different angles in turn.
                    + $"time={Game1.timeOfDay} interval={Game1.gameTimeInterval} clock={GameClock.MinutesNow():0.00} "
                    // Game1.ticks is per screen too; the shared caches age their entries by
                    // SharedTicks, printed beside it, which should read the same on every screen.
                    + $"ticks={Game1.ticks} sharedTicks={SharedTicks.Now} "
                    + $"arrivalWalks={ShadowRenderer.ArrivalWalksFor(Context.ScreenId)}({ShadowRenderer.ArrivalReasonFor(Context.ScreenId)}) "
                    + Pipeline.DescribeCameraKeyedCaches(), LogLevel.Info);
            if (watching)
                ShadowRenderer.ForgetArrivalWalks(Context.ScreenId);
            if (RenderPipeline.DebugChannel != DebugOverlayChannel.Off)
                Pipeline.DrawDebugOverlay(e.SpriteBatch);
        }

        /// <summary>
        /// Bake the player's silhouette to an offscreen target before the world batches open
        /// (a render-target swap is only safe here, not mid-batch).
        /// </summary>
        /// <summary>Before anything of the frame is drawn: let every cache forget what it read from
        /// a sheet another mod replaced in place since the last frame (see <see cref="ArtReloads"/>).
        /// Nothing to do on almost every frame.</summary>
        private void OnRendering(object? sender, RenderingEventArgs e)
        {
            if (!ArtReloads.TakeReloaded())
                return;
            int forgotten = SheetUpscaler.ForgetReloaded() + SheetPixels.ForgetReloaded() + GroundCarryingArt.ForgetReloaded()
                          + (_pipeline?.ForgetReloadedArt() ?? 0) + (_shadows?.ForgetReloadedArt() ?? 0);
            if (forgotten > 0)
            {
                ArtReloads.SheetsForgotten += forgotten;
                Monitor.Log($"[art] {forgotten} cached answer(s) about sheets another mod redrew in place were let go.", LogLevel.Trace);
            }
        }

        private void OnRenderingWorld(object? sender, RenderingWorldEventArgs e)
        {
            // The two draw-time looks read their switches here, once a frame, before the world
            // draws: the foliage sway (in the Tree/Bush shim) and the sheet upscaler (a prefix on
            // SpriteBatch.Draw). Both fall silent with the mod, so they are set before the gate.
            FoliageSway.Enabled = _config.Enabled && _config.FoliageSwayEnabled;
            ShadowRenderer.UpdateGroundedLook(_config);
            HorseArtShadow.Update(_config);
            FoliageSway.Strength = Math.Clamp(_config.FoliageSwayStrength, 0f, 2f);
            FoliageSway.Speed = Math.Clamp(_config.FoliageSwaySpeed, 0.25f, 2f);
            FoliageSway.GustSpanTiles = Math.Clamp(_config.FoliageSwayGustSpan, 4f, 40f);
            FoliageSway.CropsEnabled = _config.FoliageSwayCrops;
            FoliageSway.GrassEnabled = _config.FoliageSwayGrass;
            FoliageSway.GrassSmoothShake = _config.Enabled && _config.GrassSmoothShake;
            FoliageSway.GrassSwaysThisFrame = 0;
            FoliageSway.WindPixelsPerSecond = PrecipitationSystem.WindPixelsPerSecond;
            FoliageSway.StripDrawsThisFrame = 0;
            FoliageSway.CropSwaysThisFrame = 0;
            FoliageSway.CropDrawsThisFrame = 0;
            SheetUpscaler.Enabled = _config.Enabled && _config.SheetUpscaleEnabled;
            SheetUpscaler.WorldEnabled = _config.SheetUpscaleWorld;
            SheetUpscaler.CharactersEnabled = _config.SheetUpscaleCharacters;
            SheetUpscaler.PortraitsEnabled = _config.SheetUpscalePortraits;
            SheetUpscaler.ItemsEnabled = _config.SheetUpscaleItems;
            SheetUpscaler.InterfaceEnabled = _config.SheetUpscaleInterface;
            SheetUpscaler.SmoothnessByFamily[(int)SheetUpscaler.ArtFamily.World] = _config.SheetUpscaleSmoothnessWorld;
            SheetUpscaler.SmoothnessByFamily[(int)SheetUpscaler.ArtFamily.Characters] = _config.SheetUpscaleSmoothnessCharacters;
            SheetUpscaler.SmoothnessByFamily[(int)SheetUpscaler.ArtFamily.Portraits] = _config.SheetUpscaleSmoothnessPortraits;
            SheetUpscaler.SmoothnessByFamily[(int)SheetUpscaler.ArtFamily.Items] = _config.SheetUpscaleSmoothnessItems;
            SheetUpscaler.SmoothnessByFamily[(int)SheetUpscaler.ArtFamily.Interface] = _config.SheetUpscaleSmoothnessInterface;
            SheetUpscaler.Style = _config.SheetUpscaleStyle;
            SheetUpscaler.SoftKernel = _config.SheetUpscaleSoftKernel;
            SheetUpscaler.KernelByFamily[(int)SheetUpscaler.ArtFamily.World] = _config.SheetUpscaleKernelWorld;
            SheetUpscaler.KernelByFamily[(int)SheetUpscaler.ArtFamily.Characters] = _config.SheetUpscaleKernelCharacters;
            SheetUpscaler.KernelByFamily[(int)SheetUpscaler.ArtFamily.Portraits] = _config.SheetUpscaleKernelPortraits;
            SheetUpscaler.KernelByFamily[(int)SheetUpscaler.ArtFamily.Items] = _config.SheetUpscaleKernelItems;
            SheetUpscaler.KernelByFamily[(int)SheetUpscaler.ArtFamily.Interface] = _config.SheetUpscaleKernelInterface;
            SheetUpscaler.SteadyReadSpread = _config.SheetUpscaleSteadyRead;
            SheetUpscaler.SoftDeposterize = _config.SheetUpscaleGradientSmoothing;
            ScreenZoomFilter.Enabled = _config.Enabled && _config.ZoomAreaFilter;
            MapScreenshotEffects.Enabled = _config.Enabled && _config.MapScreenshotEffects;
            SheetUpscaler.BeginFrame();
            // The mine's floor number leaves the world layer whenever the chain will run over it,
            // and OnRenderedWorld draws it back after the chain.
            HarmonyPatcher.HoistMineFloorNumber = EffectsActive && !(Game1.game1?.takingMapScreenshot ?? false);
            // The fishing cast meter likewise, so the water does not mirror it.
            HarmonyPatcher.HoistCastMeter = HarmonyPatcher.HoistMineFloorNumber;
            // A map screenshot is the game's own picture of the whole location, drawn in chunks:
            // no bakes, shadows, reflections or chain for it (see GameIsTakingMapScreenshot).
            if (!_config.Enabled || HarmonyPatcher.StandingAside)
                return;
            // Author freeze: the game's own draw-time clock is pinned along with ours, or a
            // campfire's flame keeps two captures of one frozen frame from ever matching.
            // Not in a map screenshot: the shot runs inside the game's update, and the pinned time
            // would leak into the rest of that tick and into the next chunk's draw.
            if (!MapScreenshotEffects.Active)
                Determinism.HoldGameTimeForDraw();
            // Whether this frame's world draw is worth recording for the sprite relief: the
            // pipeline knows, because it also knows whether the relief is still fading out.
            SpriteDrawRecorder.Wanted = Pipeline.WantsSpriteRecording(_config) || SpriteDrawRecorder.WaitingForAnswer;
            Determinism.HoldFarmerEyesOpenForDraw();

            // Golden hour: ComputeSun is static, so the day's-edge stretch dial is captured
            // here once per frame, before any bake or draw asks where the sun is.
            ShadowRenderer.GoldenHourStrengthNow = Math.Clamp(_config.GoldenHourStrength, 0f, 1f);
            ShadowRenderer.SunSeasonStrengthNow = Math.Clamp(_config.SunSeasonStrength, 0f, 1f);
            // And which side the sun stands on, for the same reason and at the same moment: every
            // bake and every draw this frame has to be told the same answer, or half the scene
            // lights from one side and half from the other.
            ShadowRenderer.SunBearingRadiansNow = Microsoft.Xna.Framework.MathHelper.ToRadians(_config.ShadowSunBearing);
            // Turned round, the sun swings across through noon over about a second rather than
            // throwing every shadow to the other side in one frame. Frozen captures settle at once.
            float sunDirectionTarget = _config.ShadowSunPathMirrored ? -1f : 1f;
            float sunDirectionStep = (float)Game1.currentGameTime.ElapsedGameTime.TotalSeconds * 2f;
            ShadowRenderer.SunPathDirectionNow = Determinism.Settle(
                ShadowRenderer.SunPathDirectionNow + Math.Clamp(sunDirectionTarget - ShadowRenderer.SunPathDirectionNow, -sunDirectionStep, sunDirectionStep),
                sunDirectionTarget);
            // And where the sun stands for the LIGHT, which is its own answer: the two halves of
            // this mod have never agreed about it, so each carries its own and equal numbers mean
            // they finally do.
            ShadowRenderer.SunlightBearingRadiansNow = Microsoft.Xna.Framework.MathHelper.ToRadians(_config.SunlightBearing);
            // And how much sharper a shadow is at the contact than at its tip, read by the bake
            // paths, which are static for the same reason the two above are.
            ShadowRenderer.ContactHardnessNow = Math.Clamp(_config.ShadowContactHardness, 0f, 1f);
            ShadowRenderer.BakeDepthNow = ShadowRenderer.BakeDepthFor(_config.DirectionalShadowStrength);
            // And how far the soft edge is stretched along the shadow rather than being the same
            // width all the way round, read by the same static bake paths.
            ShadowRenderer.PenumbraStretchNow = Math.Clamp(_config.ShadowPenumbraStretch, 0f, 1f);
            // And the colour the shadows are drawn in, settled once per screen per frame for the
            // same reason: every bake path and both shadow shaders read it.
            ShadowRenderer.UpdateShadowInk(_config, Context.ScreenId);
            // And how much the watered dirt sparkles, read by the HoeDirt draw hook inside the
            // game's batch a moment later.
            _pipeline?.UpdateWateredSoilSparkle(_config);

            // Hand both renderers over to this screen before anything reads a cache. On a split
            // screen this handler runs once per screen per frame, and everything remembered
            // between frames below is built around where one camera is looking.
            _shadows ??= new ShadowRenderer();
            Pipeline.BeginScreen(MapScreenshotEffects.ScreenId(Context.ScreenId));
            _shadows.BeginScreen(MapScreenshotEffects.ScreenId(Context.ScreenId));

            // Player silhouette + colour bake FIRST: the reflection below stamps the player
            // from it, so baking afterwards mirrored last frame's pose. It also has to run
            // when only the reflection needs it — see PreparePlayer, where the shadow-only
            // toggle used to freeze the mirrored player at whatever pose was baked last.
            bool prepPlayer = _config.DirectionalShadowsEnabled
                || (_config.WaterReflection && WorldReady.Now);
            // Screen 0 owns the clock. This runs once per SCREEN, and in split screen the gap
            // between two of these calls is half of what the player sees.
            FrameCost.NextFrame(Context.ScreenId == 0);
            if (prepPlayer)
            {
                _shadows ??= new ShadowRenderer();
                ShadowRenderer.DiagnosticMonitor = _config.DebugLogging ? Monitor : null;
                ShadowRenderer.SharedMonitor = Monitor;
                long t0 = FrameCost.Begin(FrameCost.Part.ShadowPrepare);
                // The three parts are timed on their own into the report (ChainSteps): this row
                // is the largest thing the mod does on a split screen and it did not say which.
                // The device is fetched BEFORE the timer starts: the property reaches through
                // MonoGame's device manager, and a split screen asks for it three times a frame
                // per screen.
                GraphicsDevice bakeDevice = Game1_GraphicsDevice;
                long shadowStep = RenderPipeline.ChainStepBegin();
                _shadows.PreparePlayer(bakeDevice, _config);
                Pipeline.ChainStepEnd(RenderPipeline.ChainStep.PlayerBake, shadowStep);
                shadowStep = RenderPipeline.ChainStepBegin();
                // Co-op partners get their own silhouette, baked in the same window where a
                // render-target swap is legal. Costs nothing in single player: the list is empty.
                _shadows.PrepareOtherFarmers(bakeDevice, Game1.currentLocation, _config);
                Pipeline.ChainStepEnd(RenderPipeline.ChainStep.OtherFarmerBakes, shadowStep);
                shadowStep = RenderPipeline.ChainStepBegin();
                // A building's shadow is too big to be a sprite among sprites, so it is stamped
                // into a coverage mask here and applied by the effect chain as a change in the
                // light (RenderBuildingShadow). Same window as the bakes above, same reason: it
                // swaps render targets, which is only legal before the world batches open.
                _shadows.BuildBuildingSunShadowMask(bakeDevice, _config);
                Pipeline.ChainStepEnd(RenderPipeline.ChainStep.BuildingMask, shadowStep);
                double ms = FrameCost.End(FrameCost.Part.ShadowPrepare, t0);
                if (_config.DebugLogging) _prepareMilliseconds += ms;
            }


            // The player's frame for the glass, when it differs from the one the world draws.
            // Same window: a render-target swap is only safe before the world batches open.
            if (_config.WindowReflectionEnabled && WorldReady.Now)
                _pipeline?.BakeWindowReflectionPlayer(_config);

            // What the location drew for itself last frame is closed off by the sprite mask bake. With
            // the water off that bake never runs, and the window reflection still reads the list (the
            // bus's glass), so it is closed here instead, or it would grow a frame's worth every frame.
            if (!(_config.WaterEnabled || _config.WaterReflection) && LocationDrawHook.Enabled)
                LocationDrawHook.BeginFrame();

            // Per-frame water sprite mask (ducks/NPCs/critters on water must not ripple).
            // Baked here because a render-target swap is only safe before the world batches open.
            bool waterAskedForScenery = false;
            // Wet puddles borrow the flipped-entity mirror, so the bake must also run when the
            // water reflection itself is off, or a rainy lake-less farm shows empty pools.
            bool wetWantsMirror = _pipeline?.WetWorldWantsEntityMirror == true;
            bool wetWantsSpriteMask = _pipeline?.WetWorldWantsSpriteMask == true;
            if ((_config.WaterEnabled || _config.WaterReflection) && WorldReady.Now)
            {
                _pipeline?.BakeWaterSpriteMask();
                // P3b: flipped-entity reflection layer (player/NPCs/animals/trees), built
                // by construction instead of trusting whatever sits above on screen.
                if (_config.WaterReflection || wetWantsMirror)
                {
                    _pipeline?.BakeWaterReflection(_config);
                    // P3c: sprite-free map render — the mirror's source, so an excluded
                    // sprite shows the true map pixels behind it instead of a sky hole.
                    _pipeline?.BakeSceneryReflection();
                    waterAskedForScenery = true;
                }
            }
            // With water off entirely but puddles live, the entity mirror still has to exist.
            if (!_config.WaterEnabled && !_config.WaterReflection && WorldReady.Now)
            {
                // The wet ground stands sprites in front of its puddles by the same mask.
                if (wetWantsSpriteMask)
                    _pipeline?.BakeWaterSpriteMask();
                if (wetWantsMirror)
                    _pipeline?.BakeWaterReflection(_config);
            }
            // The windows read the same source to show the street in the glass, and they are
            // usually standing on a street with no water on it, so they ask for it themselves
            // when the water pass had no reason to.
            if (!waterAskedForScenery && _pipeline?.WindowsWantSceneryMirror == true)
                _pipeline.BakeSceneryReflection();

            if (RenderPipeline.BenchExtraShadowRuns > 0)
                RunBenchmarkShadowRepeats(RenderPipeline.BenchExtraShadowRuns);
            else if (_benchmarkRenderTarget != null && !RenderPipeline.BenchRunning)
            {
                // A full-window target is megabytes. It exists for ten seconds every time somebody
                // presses the benchmark button, and there is no reason to keep it after that.
                _benchmarkRenderTarget.Dispose();
                _benchmarkRenderTarget = null;
            }
        }

        // Scratch surface for the benchmark's extra shadow passes. Sized to the window: the pass
        // draws in screen space, so anything smaller would measure less fill than it really costs.
        private SpriteBatch? _benchmarkSpriteBatch;
        private RenderTarget2D? _benchmarkRenderTarget;

        /// <summary>
        /// Run the shadow pass a few extra times into a scratch target so the benchmark can take
        /// its slope. Nothing drawn here reaches the screen.
        ///
        /// <para>
        /// It has to happen in this event because a render-target swap is only safe before the
        /// world batches open, and it has to be a scratch target because drawing the shadows again
        /// into the real one would stack them and darken the picture for the length of the run.
        /// </para>
        ///
        /// <para>
        /// The repeats find every per-caster bake already warm, so what they measure is the
        /// recurring per-frame draw rather than the one-off bakes. That is the honest thing to
        /// report as a per-frame cost, and it is also the number that grows with a heavy mod list.
        /// A benchmark must never cost the player their frame, so the whole thing is guarded.
        /// </para>
        /// </summary>
        private void RunBenchmarkShadowRepeats(int runs)
        {
            if (_shadows == null || !_config.DirectionalShadowsEnabled)
                return;
            try
            {
                var device = Game1_GraphicsDevice;
                int w = Math.Max(1, device.PresentationParameters.BackBufferWidth);
                int h = Math.Max(1, device.PresentationParameters.BackBufferHeight);
                if (_benchmarkRenderTarget == null || _benchmarkRenderTarget.Width != w || _benchmarkRenderTarget.Height != h)
                {
                    _benchmarkRenderTarget?.Dispose();
                    _benchmarkRenderTarget = VramTally.Track(new RenderTarget2D(device, w, h, false, SurfaceFormat.Color, DepthFormat.None), "scene capture");
                }
                _benchmarkSpriteBatch ??= new SpriteBatch(device);

                var previous = device.GetRenderTargets();
                ShadowRenderer.BenchmarkAmplifying = true;
                try
                {
                    device.SetRenderTarget(_benchmarkRenderTarget);
                    for (int i = 0; i < runs; i++)
                    {
                        _benchmarkSpriteBatch.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, SamplerState.PointClamp);
                        _shadows.DrawInto(_benchmarkSpriteBatch, _config);
                        _benchmarkSpriteBatch.End();
                    }
                }
                finally
                {
                    ShadowRenderer.BenchmarkAmplifying = false;
                    device.SetRenderTargets(previous);
                }
            }
            catch (Exception ex)
            {
                Monitor.Log($"[bench] shadow measurement skipped: {ex.Message}", LogLevel.Trace);
            }
        }

        // Perf probes (DebugLogging only): where the frame time actually goes, so stutter
        // reports can be pinned to a subsystem instead of guessed at.
        private double _prepareMilliseconds, _drawMilliseconds, _maxDrawMilliseconds;
        /// <summary>The frame the texture-unit guard was last run for; see OnRenderingStep.</summary>
        private int _samplerGuardFrame = -1;
        private int _performanceFrameCount;

        /// <summary>
        /// Inject sprite shadows into the game's own World_Sorted pass (FrontToBack), so
        /// they depth-sort correctly: over the ground, under trees/objects/sprites.
        /// </summary>
        private void OnRenderingStep(object? sender, RenderingStepEventArgs e)
        {
            // On EVERY render step, not once a frame. This mod's own passes run in the middle of
            // the frame and leave the high texture units holding their targets; the menus and the
            // HUD are drawn in later steps of the same frame, and anything that reads a sheet with
            // GetData then (a content pack loading art the first time a menu shows it, a costume
            // mod composing a portrait) parks that sheet on one of those units. 1.7.5 released them
            // on every step as part of the blur fix; 2.0.0 moved it to the first step only, so the
            // units stayed ours for the rest of the frame, which is the window that fix closed. A
            // player then reported item icons soft beside crisp ones on 2.0.0. Fifteen writes of
            // null to slots that are usually empty already are not worth that risk.
            TextureUnitGuard.ReleaseHighUnits(Game1.graphics.GraphicsDevice);
            // The slot count, though, cannot change between the steps of one frame.
            if (_samplerGuardFrame != Game1.ticks)
            {
                _samplerGuardFrame = Game1.ticks;
                // MonoGame is not asked to walk sampler slots nothing can reach (see
                // TextureUnitGuard.CapSamplerSlots): a length check on every frame but the first.
                TextureUnitGuard.WantedSamplerSlots = _config.LimitSamplerSlots ? TextureUnitGuard.DefaultSamplerSlots : 0;
                TextureUnitGuard.HoldSamplerSlots(Game1.graphics.GraphicsDevice, Monitor);
                TextureBindRepair.Hold(Monitor);
            }
            if (e.Step == StardewValley.Mods.RenderSteps.World_AlwaysFront)
                MistLayers.AlwaysFrontStepBegins();
            if (e.Step != StardewValley.Mods.RenderSteps.World_Sorted)
                return;
            // The sorted world batch is what the sprite relief replays (see SpriteDrawRecorder);
            // the recorder decides for itself whether anyone wants this frame.
            SpriteDrawRecorder.BeginWorldSorted();
            if (!_config.Enabled || HarmonyPatcher.StandingAside)
                return;
            // The people in the glass go into the same sorted batch, at the sill's depth, so a
            // body in front of a window covers its own reflection.
            if (WorldReady.Now)
            {
                _pipeline?.DrawWindowReflections(e.SpriteBatch, _config);
                // Dust lies ON the ground, beside the people standing on it, so it goes into the
                // sorted batch at its own depth rather than being stamped over the finished frame.
                _pipeline?.DrawGroundParticles(e.SpriteBatch, _config);
                if (_config.ParticlesEnabled)
                    _pipeline?.DrawFootprints(e.SpriteBatch, _config);
            }
            if (!_config.DirectionalShadowsEnabled)
                return;
            _shadows ??= new ShadowRenderer();
            ShadowRenderer.DiagnosticMonitor = _config.DebugLogging ? Monitor : null;
            long t0 = FrameCost.Begin(FrameCost.Part.ShadowDraw);
            _shadows.DrawInto(e.SpriteBatch, _config);
            _shadows.WatchPlayerShadow(Monitor);
            double ms = FrameCost.End(FrameCost.Part.ShadowDraw, t0);
            if (_config.DebugLogging)
            {
                _drawMilliseconds += ms;
                if (ms > _maxDrawMilliseconds) _maxDrawMilliseconds = ms;
                if (++_performanceFrameCount >= 300)
                {
                    Monitor.Log($"[perf] shadows over {_performanceFrameCount} frames: prepare avg={_prepareMilliseconds / _performanceFrameCount:0.00}ms, "
                        + $"draw avg={_drawMilliseconds / _performanceFrameCount:0.00}ms max={_maxDrawMilliseconds:0.00}ms.", LogLevel.Debug);
                    _prepareMilliseconds = _drawMilliseconds = _maxDrawMilliseconds = 0; _performanceFrameCount = 0;
                }
            }
        }

        private void OnRenderedStep(object? sender, RenderedStepEventArgs e)
        {
            // Two boundaries, not one. The sorted step ends where the sprites do, and the map's
            // front layers are drawn after it and OVER it: they belong in the recording (they are
            // what covers a farmer standing behind a building), but as their own pass. The list
            // closes at the always-front step, before the weather draws, or rain and snow would
            // stamp the whole screen flat.
            if (e.Step == StardewValley.Mods.RenderSteps.World_Sorted)
                SpriteDrawRecorder.EndWorldSorted();
            else if (e.Step == StardewValley.Mods.RenderSteps.World_AlwaysFront)
            {
                SpriteDrawRecorder.EndWorldFront();
                MistLayers.AlwaysFrontStepEnds();
            }
            // The game has just drawn its own lights into its lightmap and the batch is still
            // open on it: the one moment our lit windows can push the night back too.
            else if (e.Step == StardewValley.Mods.RenderSteps.World_RenderLightmap
                     && _config.Enabled && WorldReady.Now && !HarmonyPatcher.StandingAside)
            {
                _pipeline?.DrawWindowGlowIntoGameLightmap(e.SpriteBatch, _config);
                _pipeline?.DrawParticleGlowIntoGameLightmap(e.SpriteBatch, _config);
                _pipeline?.DrawLampHaloIntoGameLightmap(e.SpriteBatch, _config);
                _pipeline?.DrawAquariumLightIntoGameLightmap(e.SpriteBatch, _config);
            }
        }

        /// <summary>The season the per-cell map answers were worked out in (see OnUpdateTicked).</summary>
        private static Season _seasonOfTheMapAnswers;

        private void OnUpdateTicked(object? sender, UpdateTickedEventArgs e)
        {
            // Timed because an input complaint has to be answerable with a number: how many updates
            // the game ran per frame it drew, and how much of each was us. Screen 0 only, since
            // this event is raised once per screen and the question is about the game's updates.
            long tickStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            // First, before anything on this screen's turn reads the shared clock (see SharedTicks).
            SharedTicks.NoteHostTick();
            Determinism.HoldGameClock();
            Determinism.FollowTheGamesTimeStep();
            OfferFirstRunGoal();
            if (Context.ScreenId == 0)
                PowerSaver.Update(_config);
            // A season changed without a new day (a mod, or the debug season command) swaps every
            // seasonal tilesheet while the maps stay the same objects, and DayStarted, which
            // forgets the per-cell neighbourhoods, never fires: the smoothed ground kept reading
            // its edges from the old season's art and drew a line round every tile (found 16 Oct
            // 2026, summer grass edges round winter snow until the map was entered again).
            if (Game1.season != _seasonOfTheMapAnswers)
            {
                _seasonOfTheMapAnswers = Game1.season;
                MapTileNeighbours.ForgetMapAnswers();
            }
            // The entity mirror's slot readback, on the tick and not in the draw. Read mid-draw it
            // waited for everything the card had queued, one frame late or two: an 8 to 14 ms
            // frame per new body on the pier with twelve ducks. Here the last frame has been
            // presented and the card is between frames, so the same read is the copy alone.
            _pipeline?.CollectSelfDrawnMeasure();
            _pipeline?.CollectExposureMeter();
            WindySpells.Enabled = _config.Enabled && _config.WindySpellsEnabled;
            WindySpells.Strength = _config.WindySpellsStrength;
            WindySpells.Update(1f / 60f);
            // Art that carries its own ground, found from the sprites the last frame drew, so the
            // relief can take back the box it bevelled round the landslide. A sheet read, on the tick.
            if (_config.Enabled && _config.SpriteReliefEnabled && _config.FloodLightingEnabled)
                GroundCarryingArt.Notice();

            // Resource maintenance lives HERE, on the game's own tick, and not on any render
            // path, because every render path in this mod is gated on the mod being switched on.
            // Both earlier attempts put the release behind such a gate and both measured as
            // doing nothing: the first inside PreparePlayer (skipped when directional shadows
            // are off, 85 MB stayed held), the second on the chain's inactive return (never
            // reached, because OnRenderingWorld returns before it when Enabled is false, and
            // 147.8 MB stayed held through forty-five seconds of being switched off). A
            // switched-off mod runs no render code by design; the tick is the one path its own
            // gates cannot skip, so that is where giving things back belongs.
            // Each release decides for itself whether its resource is wanted RIGHT NOW, rather
            // than trusting some render path to have reset a counter. The render paths are the
            // ones that stop running when the mod is switched off, which is the whole problem.
            bool shadowsWanted = _config.Enabled && !ZoomGuard.TooFarOut
                && (_config.DirectionalShadowsEnabled || _config.WaterReflection);
            _shadows?.ReleaseIdleTargets(shadowsWanted);
            Pipeline.ReleaseIdleChainTargets(EffectsActive);
            // Glass that returns the street wants the mirror's scenery as much as water does. Left
            // out, a street with windows and no water released the cache every five seconds and
            // rebuilt the whole of it on the next frame.
            Pipeline.ReleaseIdleWaterTargets(_config.Enabled && !ZoomGuard.TooFarOut
                && (((_config.WaterEnabled || _config.WaterReflection)
                        && (Pipeline.AnyScreenHasWaterOnScreen || Pipeline.AnyScreenLocationHasWater))
                    || Pipeline.WetWorldWantsEntityMirror
                    || Pipeline.WindowsWantSceneryMirror));
            _camera.Update(_config);
            LightningEffects.Update(_config);
            ShadowSuppression.SuppressVanillaShadows = ShadowRenderer.ShadowsActiveNow(_config);
            bool gameShadowWhenOff = _config.CharactersSwitchedOffUseGameShadow;
            bool gameShadowAlways = _config.CharactersKeepGameShadowToo;
            ShadowSuppression.GameShadowForPlayer = gameShadowAlways || (gameShadowWhenOff && !_config.DirectionalShadowPlayer);
            ShadowSuppression.GameShadowForVillagers = gameShadowAlways || (gameShadowWhenOff && !_config.DirectionalShadowVillagers);
            ShadowSuppression.GameShadowForCreatures = gameShadowAlways || (gameShadowWhenOff && !_config.DirectionalShadowCreatures);
            // Suppress the BUSH blob (fixed-direction, fights our cast); the TREE blob is kept
            // (not patched) as a base anchor under the canopy.
            // Only hide the vanilla drifting cloud when OUR cloud shadow is actually on —
            // otherwise turning Cloud Shadows off silently removed vanilla clouds too.
            ShadowSuppression.SuppressVanillaClouds = _config.Enabled && _config.SuppressVanillaCloudShadow && _config.CloudShadowEnabled;
            // GGR interop: skipping the Cloud critter's DRAW (Cloud_Draw_Prefix) leaves it in
            // location.critters, so Global God Rays still dims its rays "under" the now-invisible
            // cloud shadow. Remove the Cloud critters outright while we suppress them, so nothing
            // downstream reacts to a shadow that no longer renders. (Our own cloud shadows come
            // from the CloudShadow shader stage, not this critter, so nothing of ours is lost.)
            if (ShadowSuppression.SuppressVanillaClouds && WorldReady.Now)
                Game1.currentLocation?.critters?.RemoveAll(c => c is StardewValley.BellsAndWhistles.Cloud);
            ShadowSuppression.SuppressVanillaObjectShadows = _config.DirectionalShadowObjects && ShadowRenderer.SunShadowActive(_config);
            // Big-craftable blobs are replaced in BOTH paths (sun directional + indoor/night contact),
            // so gate on ShadowsActiveNow, not just the sun path.
            ShadowSuppression.SuppressVanillaBlobShadows = _config.DirectionalShadowObjects && ShadowRenderer.ShadowsActiveNow(_config);
            // Sun path only: our critter silhouettes draw only under the sun, so on rainy days the
            // vanilla critter blob stays (better a blob than no shadow at all).
            ShadowSuppression.SuppressVanillaCritterShadows = _config.DirectionalShadowObjects && ShadowRenderer.SunShadowActive(_config);
            // Asked for from the config menu: opened once that menu has closed and the player is free.
            if (GmcmRegistration.TunerAsked && Context.IsPlayerFree)
            {
                GmcmRegistration.TunerAsked = false;
                ToggleTuner();
            }
            if (Context.ScreenId == 0)
                FrameCost.NoteUpdateTick((System.Diagnostics.Stopwatch.GetTimestamp() - tickStarted)
                                         * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
        }

        /// <summary>QuickSave (Save Midday) loads its quick save on F7, which is also this mod's
        /// on/off key out of the box: loading a quick save switched Radiance off, and loading it
        /// again switched it back on (reported by HoangTuDaa18). While QuickSave is installed and
        /// the key here is still the default F7, the key is left to QuickSave; a key the player
        /// chose for us is always ours.</summary>
        private bool ToggleKeyBelongsToQuickSave()
        {
            if (_quickSaveInstalled == null)
            {
                _quickSaveInstalled = Helper.ModRegistry.IsLoaded("DLX.QuickSave");
                if (_quickSaveInstalled == true && IsDefaultToggleKey())
                    Monitor.Log("QuickSave loads its quick save with F7, the same key that switches Radiance on and off. "
                        + "F7 is left to QuickSave; choose another key for Radiance under ToggleKey in config.json "
                        + "if you want one.", LogLevel.Info);
            }
            return _quickSaveInstalled == true && IsDefaultToggleKey();
        }
        private bool? _quickSaveInstalled;
        private bool IsDefaultToggleKey() => _config.ToggleKey.ToString() == new StardewModdingAPI.Utilities.KeybindList(SButton.F7).ToString();

        private void OnButtonsChanged(object? sender, ButtonsChangedEventArgs e)
        {
            if (!Context.IsWorldReady)
                return;

            if (_config.ToggleKey.JustPressed() && !ToggleKeyBelongsToQuickSave())
            {
                _config.Enabled = !_config.Enabled;
                HarmonyPatcher.ForceBufferDraw = EffectsActive;
                SettingsBackup.WriteConfig(Helper, _config);
                Game1.addHUDMessage(HUDMessage.ForCornerTextbox($"SDV-Radiance: {(_config.Enabled ? "ON" : "OFF")}"));
            }

            if (_config.TunerKey.JustPressed())
                ToggleTuner();

            // Pointing at the thing and then typing in the console window is not possible: the
            // pointer has to leave the game to reach the keyboard, and the answer would be about
            // wherever it landed. A key asks about where the mouse is at the moment it is pressed.
            if (_config.InspectDrawKey.JustPressed())
            {
                var at = new Microsoft.Xna.Framework.Point(Game1.getMouseX(), Game1.getMouseY());
                SpriteDrawRecorder.AskWhatDrew(at);
                Game1.addHUDMessage(HUDMessage.ForCornerTextbox($"Radiance: asking what drew {at.X},{at.Y} - see the SMAPI console"));
            }
        }

        /// <summary>Ticks left before the first-run question opens the tuner by itself, counted only
        /// while the player is free; zero when there is nothing to ask.</summary>
        private int _firstRunGoalOpensIn = FirstRunGoalWait;

        /// <summary>Two seconds of the player standing free, so the day's fade-in is over first.</summary>
        private const int FirstRunGoalWait = 120;

        /// <summary>A first install opens the tuner by itself once, the first time the player is free
        /// in a save, so the question of what they want from the mod is not left for someone who never
        /// presses F6. Once a launch: closing it without an answer leaves the question for the next
        /// time F6 opens.</summary>
        private void OfferFirstRunGoal()
        {
            if (_firstRunGoalOpensIn <= 0 || Context.ScreenId != 0)
                return;
            if (_config.FirstRunGoal != RadianceTunerMenu.FirstRunGoalAsk)
            {
                _firstRunGoalOpensIn = 0;
                return;
            }
            if (!Context.IsPlayerFree || Game1.activeClickableMenu != null)
                return;
            if (--_firstRunGoalOpensIn == 0)
                ToggleTuner();
        }

        /// <summary>Open the tuner, or close it if it is already open. Behind a method because the
        /// key is not the only way in any more: a console command opens it too, which is the only
        /// way to reach it from a script. The game reads input through SDL rather than through
        /// window messages, so a synthesised keypress never arrives, and checking a UI change meant
        /// asking a person to press F6.</summary>
        internal void ToggleTuner()
        {
            if (Game1.activeClickableMenu is RadianceTunerMenu tuner)
                tuner.SlideClosed();
            else if (Context.IsPlayerFree)
            {
                // The search matches a setting's name in every language the mod has, so an English
                // word finds the setting in a Thai menu and the other way round.
                RadianceTunerMenu.TextsInEveryLanguage ??= TextsInEveryLanguage;
                Game1.activeClickableMenu = new RadianceTunerMenu(
                    _config,
                    translate: I18n,
                    onChange: () => HarmonyPatcher.ForceBufferDraw = EffectsActive,
                    onSave: () => { SettingsBackup.WriteConfig(Helper, _config); SettingsLog.MarkChanged(); });
            }
        }

        /// <summary>A key's text in every language the mod carries, for the tuner's search.</summary>
        private IEnumerable<string> TextsInEveryLanguage(string key)
            => Helper.Translation.GetInAllLocales(key).Values.Select(text => text.ToString()).Where(text => !string.IsNullOrWhiteSpace(text));

        /// <summary>The Nexus id of every installed mod, from its manifest's update keys
        /// ("Nexus:18487", sometimes with "@subkey" after it). Whatever a manifest holds, this never
        /// throws: a mod in the author's own list had a null update key, and the exception took
        /// the rest of the launch handler with it, the config menu included (16 Oct 2026).</summary>
        private System.Collections.Generic.List<string> InstalledNexusIds()
        {
            var ids = new System.Collections.Generic.List<string>();
            foreach (IModInfo mod in Helper.ModRegistry.GetAll())
            {
                string[]? keys = mod?.Manifest?.UpdateKeys;
                if (keys == null)
                    continue;
                foreach (string? key in keys)
                {
                    if (string.IsNullOrEmpty(key) || !key.StartsWith("Nexus:", StringComparison.OrdinalIgnoreCase))
                        continue;
                    string id = key[6..];
                    int extra = id.IndexOfAny(['@', '?']);
                    ids.Add((extra >= 0 ? id[..extra] : id).Trim());
                }
            }
            return ids;
        }

        private void OnGameLaunched(object? sender, GameLaunchedEventArgs e)
        {
            ScaleUpArt.Find(Monitor);
            // The outfit mod tells the shadow bakes when its farmer's look changed (see Integrations.OutfitAppearance).
            Integrations.OutfitAppearance.Connect(Helper.ModRegistry, Monitor);
            if (_harmony != null)
                ShadowSuppression.LeanDynamicShaderCanopies(_harmony, Monitor);

            // Before the menus are made: they offer the curtain dials only with curtains installed.
            try { LabelStore.FindCurtainWindows(Helper.DirectoryPath, InstalledNexusIds(), Monitor); }
            catch (Exception error) { Monitor.Log($"[windows] curtain check skipped: {error.Message}", LogLevel.Trace); }
            GmcmRegistration.Register(Helper, ModManifest, Monitor, I18n,
                config: () => _config,
                replaceConfig: fresh => _config = fresh,
                refreshForceBufferDraw: () => HarmonyPatcher.ForceBufferDraw = EffectsActive,
                getPipeline: () => _pipeline);

            // Hand-painted liquid ground truth, shipped in labels/ and read ONCE. It is versioned
            // data, not live state: it changes when this mod updates, so there is no file watching.
            //
            // Other mods may add their own labels for their own art, which is what makes the
            // labelling tool worth publishing: an author can paint their sheets and ship the result
            // without this mod having to bundle it. A pack may only paint art its own mod supplies.
            LabelStore.IsPackInstalled = Helper.ModRegistry.IsLoaded;
            LabelStore.Instance = new LabelStore(
                System.IO.Path.Combine(Helper.DirectoryPath, "labels"),
                LabelPacks.Discover(Helper.DirectoryPath, Monitor), Monitor);
            if (LabelStore.Instance.Any)
                Monitor.Log($"Water labels loaded: {LabelStore.Instance.SheetCount} sheets, "
                    + $"{LabelStore.Instance.TileCount} tiles"
                    + (LabelStore.Instance.PackCount == 0
                        ? "."
                        : $", including {LabelStore.Instance.PackCount} pack(s) from other mods."),
                    LogLevel.Info);
            else
                Monitor.Log("No water labels found in labels/ — falling back to colour classification.", LogLevel.Warn);
            // Looks other mods offer the player in F6 (radiance-looks.json): offered, never applied
            // until picked, so a settings mod no longer has to write over this mod's config.json.
            LookPacks.Load(Helper.DirectoryPath, _config, Monitor);

            // Draw-call-accurate water discovery: patch drawWaterTile on GameLocation AND every
            // loaded override (mod location classes included) — hence GameLaunched, not Entry.
            WaterDrawHook.Install(_harmony!, Monitor);

            // A location that paints something of its own - Ginger Island's boat - draws it from
            // fields no layer, label or entity list can see. Bracket those draws so the water
            // knows where their art landed.
            LocationDrawHook.Apply(_harmony!, Monitor);

            // A character class from another mod that paints its own blob shadow (Custom
            // Companions) hides the vanilla one, which read to the shadow pass as "no shadow": its
            // creatures cast nothing and kept their blob. Its draws go through a shim that says so.
            ShadowSuppression.PatchSelfDrawnCharacters(_harmony!, Monitor);

            // The verification harness freezes the render clock and dumps twice; villagers and the
            // creatures other mods derive from NPC keep walking through that, so their update is
            // held too. Every loaded assembly, hence GameLaunched.
            HarmonyPatcher.HoldCharactersWhileFrozen(_harmony!, Monitor);

            // If another mod also rewrites the weather draw, two replacements fight over one
            // slot and the player cannot tell whose rain is broken. Yield for the session and
            // say so once; the config value itself is left alone.
            HarmonyPatcher.DetectForeignWeatherPatches(Monitor);

            // Say in the log who owns our animation clock. An uncapper has a real reason to patch
            // it and one of them does, but until this line existed a patched clock was invisible
            // from inside and from any log a player could send: a flicker hunt on 2026-09-01 ran
            // all night and ended there. Nothing is changed by this, it is only said out loud.
            HarmonyPatcher.LogForeignClockPatches(Monitor);

            RenderPipeline.DynamicReflectionsPresent = Helper.ModRegistry.IsLoaded("PeacefulEnd.DynamicReflections");
            if (RenderPipeline.DynamicReflectionsPresent)
                Monitor.Log("Dynamic Reflections found: its puddles win, ours stay off. Wet-ground dampness and night streaks are unaffected.", LogLevel.Info);

            StandAsideForAnotherUpscaler();
        }

        /// <summary>Mods that resample the game's art for themselves, by id and by the name a
        /// player would know them as.</summary>
        private static readonly (string Id, string Name)[] OtherUpscalers =
        [
            ("aurpine.ClearGlasses", "Clear Glasses"),
            ("ameisen.SpriteMaster", "SpriteMaster"),
        ];

        /// <summary>Turn our own Smooth art off when another mod is already doing that job.
        ///
        /// <para>Two upscalers on one sprite is not twice as smooth, it is a fight: they both
        /// patch the same draw, each hands the other a texture it did not expect, and which of
        /// them wins depends on the order SMAPI happened to load them in. The player did not ask
        /// for that and cannot see it, so this mod stands aside, in memory only, and says in the
        /// log which mod it stood aside for. config.json is not touched: uninstall theirs and ours
        /// is back the way it was set.</para></summary>
        private void StandAsideForAnotherUpscaler()
        {
            foreach ((string id, string name) in OtherUpscalers)
            {
                if (!Helper.ModRegistry.IsLoaded(id))
                    continue;
                if (_config.SheetUpscaleEnabled)
                {
                    _config.SheetUpscaleEnabled = false;
                    Monitor.Log($"{name} is installed, and it smooths the game's art already. "
                              + "This mod's own Smooth art is switched off while it is there, so the two are not "
                              + "resampling the same sprites against each other. Everything else - the lighting, "
                              + "the water, the shadows - is unaffected. Your config.json is untouched: remove "
                              + $"{name} and Smooth art comes back on by itself.", LogLevel.Info);
                }
                else
                {
                    Monitor.Log($"{name} is installed and smooths the art; this mod's Smooth art is off anyway.",
                        LogLevel.Trace);
                }
                return;
            }
        }

        private string I18n(string key) => Helper.Translation.Get(key);
    }
}
