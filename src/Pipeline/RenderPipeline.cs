using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using StardewModdingAPI;
using StardewValley;

namespace SDVRadiance
{
    /// <summary>
    /// Runs the post-processing effect chain on the game's own render target.
    ///
    /// Captures whatever target the game currently has bound
    /// (<c>GraphicsDevice.GetRenderTargets()[0]</c>) during RenderedWorld, runs the
    /// enabled stages through two full-res ping-pong buffers, and draws the result
    /// back into that SAME target. Nothing the game owns is rebound or cleared, so
    /// there's no black-world regression.
    /// </summary>
    internal sealed partial class RenderPipeline : IDisposable
    {
        private readonly IMonitor _monitor;
        private readonly GraphicsDevice _device;
        private readonly string _modDirectory;

        /// <summary>The mod's folder, for the tuner's font numbers beside its atlas.</summary>
        internal string ModDirectory => _modDirectory;

        private RenderTarget2D? _sceneRenderTarget;   // full-res capture
        private RenderTarget2D? _fullResolutionPingA;     // full-res ping-pong
        private RenderTarget2D? _fullResolutionPingB;     // full-res ping-pong
        private RenderTarget2D? _halfResolutionScratchA;       // half-res scratch
        private RenderTarget2D? _halfResolutionScratchB;       // half-res scratch
        private Effect? _bloom;
        private Effect? _colorGrade;
        private Effect? _fogEffect;
        private Effect? _cloudShadow;
        private Effect? _tiltShift;
        private Effect? _water;
        private Effect? _finishing;
        // Fused grade+vignette tail pass (1.5.0): replaces the ColorGrade and Finishing
        // stages with ONE full-screen draw whenever both are wanted and chromatic
        // aberration is dormant (CA needs neighbour samples of the graded image, which a
        // fused pass cannot reproduce exactly - those frames fall back to the two passes).
        private Effect? _tail;
        /// <summary>Render-scale upscale + RCAS sharpening (see upscale.fx). Replaces the plain
        /// stretch at no extra pass, and puts back most of what the stretch softens.</summary>
        private Effect? _upscale;
        private Effect? _lighting;

        // Dynamic lighting: per-frame light list read from Game1.currentLightSources.
        /// <summary>Lights the shader can show at once: the flood path draws eight with a
        /// shadow ray plus forty pool-only, so this is also the number of slots the ranking
        /// and the entry ramp have to guard. It must never exceed what a shader actually
        /// renders - when it did (16 here against the flood's 8) the ramp guarded a boundary
        /// nobody could see, and a light crossing the REAL one still vanished in a frame.
        ///
        /// <para>Forty-eight, up from twenty-four, because the cap was binding in ordinary rooms.
        /// Marked frame by frame while walking: the saloon offers 29 to 32 lights and town at
        /// night 30 to 50, and with 24 slots the lowest-ranked of them - big off-screen lamps
        /// whose pools still cover a third of the screen - were evicted and re-admitted with
        /// every few tiles walked, each time fading a screen-sized pool out and back in over a
        /// third of a second. No ranking can make that invisible; only a budget the scene does
        /// not fill can, so that the array changes only where a pool has already tapered to
        /// nothing. The shader skips a slot in one branch where its pool cannot reach the pixel,
        /// so the extra slots cost a distance test each, not a light each.</para></summary>
        internal const int MaxLights = 48;
        /// <summary>The lighting shader's own array size. MUST EQUAL <c>MAX_LIGHTS</c> in
        /// shaders/lighting.fx, and editing that file means recompiling it by hand with mgfxc -
        /// dotnet build only copies the .mgfxo, so a shader change that is only made in the .fx
        /// ships as the old binary.
        ///
        /// <para>This sat at 16 while <see cref="MaxLights"/> was 24, which is the very mistake
        /// the comment above it describes as already learned. Lights ranked seventeenth to
        /// twenty-fourth were ramped, counted as holding a slot, and reported by
        /// radiance_lightwatch as on screen, while the upload truncated them away: the visible cut
        /// was at 16 and every fade guarded 24. Walking moved lights across the real boundary with
        /// no fade at all, which is the flicker people reported while walking through a lit room,
        /// and it is invisible to the diagnostic because the diagnostic believed the wrong
        /// number.</para></summary>
        private const int ClassicLightSlots = MaxLights;
        private readonly Vector2[] _lightPositions = new Vector2[MaxLights];
        private readonly Vector4[] _lightShaderData = new Vector4[MaxLights]; // xyz = colour*boost, w = radiusUV
        /// <summary>1 where the light in that slot is an actual FLAME, 0 for everything else.
        /// Kept beside the array rather than folded into it because all four components of the
        /// colour vector are spoken for, and it rides into the shader in the unused z of the
        /// position instead.</summary>
        private readonly float[] _lightIsFire = new float[MaxLights];

        private int _lightCount;

                                               // water inside shore-tile art, minus opaque Buildings/Front art (pier posts,
                                               // bridges, lily pads). Effects end exactly at the real waterline.
        // Each uploaded mask is a PAIR: the spare takes the next upload while the card finishes
        // with the front (TextureDoubleBuffer). Spares are per screen, exactly as their fronts
        // are: handing one screen's front to another screen as a spare would write into a
        // texture the first screen's draw still reads, which is the wait this exists to remove.
                                                                 // G = distance above the face in this column (0 on the lip, 255 two tiles up) (Pass E2)
        private Texture2D? _fallDistanceFarTexture;              // one texel reading "far from any fall", bound when there is no field yet

        /// <summary>The fall-distance slot must never sample black (that is "on the lip and under
        /// the foam" at once, and the whole mirror would go); this one texel reads as far from
        /// any fall above and below.</summary>
        private Texture2D FallDistanceFarTexture()
        {
            if (_fallDistanceFarTexture == null || _fallDistanceFarTexture.IsDisposed)
            {
                _fallDistanceFarTexture = new Texture2D(_device, 1, 1, false, SurfaceFormat.Color);
                _fallDistanceFarTexture.SetData([new Color(255, 255, 255, 255)]);
            }
            return _fallDistanceFarTexture;
        }
        private bool[]? _waterTileFlags;         // pre-dilation water flags — GATHER/COMPOSE scratch, owned by the
                                                 // rebuild in flight, not by any screen
        // The composed water flags for the mask currently on screen. A copy taken when a
        // rebuild lands, because _waterTileFlags belongs to whatever rebuild is
        // running next and a worker thread is writing it.
        // The field this describes lives in ScreenState now; see RenderPipeline.Screens.cs.
        // Bumped every time _waterTilesInMask is refilled. The array is
        // reused in place, so nothing downstream can tell it changed by looking at it; the
        // summed-area table that answers "is there water near here" keys its cache off this.
        // The field this describes lives in ScreenState now; see RenderPipeline.Screens.cs.
        private Color[]? _waterMaskPixels;         // pixel-mask upload buffer (tilesW*16 × tilesH*16)
        private bool[]? _waterEffectBits;         // scratch bits for the close/carve passes (effect channel)
        private bool[]? _waterMarchBits;        // march-channel bits (wider close: floats never block)
        private bool[]? _tileNearSolidFlags;          // per-tile: near-solid Buildings/Front art
        private bool[]? _tileLandConnectedFlags;           // per-tile: near-solid AND connected to land (true structures)
        private int[]? _structureScrubTopScratch;        // per-column art-top scratch for the struct march scrub (16 entries)
        private int[]? _structureScrubBottomScratch;     // per-column art-bottom scratch for the struct march scrub (16 entries)
        private short[]? _waterlineTopRowByPixel;             // per-pixel: top row of this column's water run (waterline map)
        private int[]? _waterlineRowPrefixSums;               // per-row prefix sums for the shoreline smoothing window
        private int[]? _waterlineRowSampleCounts;
        private Color[]? _tileArtPixels;              // 16×16 scratch for tile-art reads
        // The whole-tilesheet pixel cache moved to SheetPixels, which the shadow pass shares: it
        // asks the same tilesheets this does and used to read and hold every one of them a second
        // time. Reading each 16×16 tile with its own texture.GetData is a separate GPU→CPU readback
        // (a pipeline flush ~1-3 ms EACH, regardless of the tiny size); walking into a fresh
        // forest/town screen touched 100+ new tiles in one gather → a ~300 ms main-thread stall.
        // Huge sheets (over SheetPixels.PixelCap) still fall back to per-region GetData.
        /// <summary>Per-tile art for sheets too big to cache whole — so even the refused path costs
        /// one readback per DISTINCT tile instead of one per tile the map happens to paint.</summary>
        private readonly System.Collections.Generic.Dictionary<(Texture2D, Rectangle), Color[]> _tileArtCache = [];
        private ref GameLocation? _prewarmedLocation => ref _screen.PrewarmedLocation;   // last location whose tilesheets we bulk-read back
        private readonly System.Collections.Generic.Dictionary<string, Texture2D?> _tilesheetTextureCache = [];
        private readonly System.Collections.Generic.Dictionary<(Texture2D, Rectangle), (bool[] bits, int count, int water)> _tileSolidBitsCache = [];
        private readonly System.Collections.Generic.Dictionary<(Texture2D, Rectangle), bool[]> _tileAnyAlphaBitsCache = [];

        /// <summary>
        /// Forget everything this pipeline read from the pixels of a sheet that was replaced in
        /// place (see <see cref="ArtReloads"/>): its normal map, the tile art and coverage the water
        /// mask was built from, the base spans lamps stand on, the sprite glass and the carve
        /// shapes. Called at the start of a frame's drawing, only on a frame that follows a reload.
        /// </summary>
        /// <remarks>When the water mask's own tile art was among it, the mask is rebuilt: the
        /// water was drawn from a picture that is no longer there.</remarks>
        /// <summary>Drop every sheet's derived normal map, so the next draw makes them again
        /// (radiance_groundart, whose switch changes what a remade map holds).</summary>
        internal void ForgetSheetNormals() => _sheetNormals.Clear();

        internal int ForgetReloadedArt()
        {
            int tileArt = ArtReloads.Forget(_tileArtCache, key => key.Item1)
                        + ArtReloads.Forget(_tileSolidBitsCache, key => key.Item1)
                        + ArtReloads.Forget(_tileAnyAlphaBitsCache, key => key.Item1);
            int forgotten = tileArt
                          + _sheetNormals.ForgetReloaded()
                          + ArtReloads.Forget(_artBaseSpan, key => key.Item1)
                          + ArtReloads.Forget(_selfDrawnContactLift, key => key.Item2)
                          + ArtReloads.Forget(_selfDrawnSheetLift, key => key.Item2)
                          + ArtReloads.Forget(_selfDrawnEmptyRetryTick, key => key.Item2)
                          + ArtReloads.Forget(_spriteGlassByPiece, key => key.Texture)
                          + ArtReloads.Forget(_entityOpaqueCache, key => key.texture);
            ForgetWindowGlassVerdicts();
            if (tileArt > 0)
            {
                MaskEpoch++;
                MaskEpochReason = "a mod replaced the picture of a tilesheet the water was read from";
            }
            return forgotten;
        }
        //
        // FLOOD's own occluder mask, kept fully separate from classic's above.
        //
        //
        // They used to share one texture and one set of origin fields, on the reasoning that
        // only one of the two builders would be "the one currently needed" per frame - written
        // down at the time as "they share it + the throttle, and are mutually exclusive per
        // frame". That was true only because both builders happened to compute the SAME
        // unpadded window, so whichever one clobbered the shared fields left behind a texture
        // and an origin that were still numerically interchangeable with what the other wanted.
        //
        //
        //
        // Padding flood's window past the screen for the sun shafts broke that coincidence.
        // Classic's build always runs after flood's in the same frame (build slot 2 follows
        // slot 1), so with both lighting systems on - the shipped default, since flood does
        // not switch classic off - classic's smaller, unpadded, Buildings-layer-only mask was
        // overwriting flood's padded one every single frame, and flood's shader read the origin
        // AND the texture back from whatever classic had just left there.
        //
        //
        //
        // This was found while chasing something else (a solid black fireplace, which turned out
        // to be an unrelated saturation overshoot in floodlight.fx) and split anyway, because two
        // systems quietly overwriting one shared cache is a landmine regardless of what it
        // happens to produce on any given frame. Two independent sets of fields cannot clobber
        // each other, whatever window size either one ever needs.
        //
        //
        // The field this describes lives in ScreenState now; see RenderPipeline.Screens.cs.
        /// <summary>Bumped by world events that change where water is without touching any other
        /// cache key: a fish pond placed/moved/removed (its water is in the mask now) or a map
        /// asset re-patched in place (Content Patcher seasonal/conditional edits). The next
        /// BuildWaterMask sees the mismatch and rebuilds immediately instead of within 10 s.</summary>
        internal static int MaskEpoch;
        /// <summary>What last bumped <see cref="MaskEpoch"/>, in words. A count of invalidations
        /// says the mask keeps being thrown away; this says who threw it. A content pack that
        /// re-patches a map on a condition can do it repeatedly, and on a heavily modded install
        /// that is indistinguishable from a fault in this mod until something names it.</summary>
        internal static string MaskEpochReason = "nothing yet";

        // Presence fades (0..1): stages ease IN when they (re)appear instead of popping.

        /// <summary>
        /// SECONDS SINCE THE LAST FRAME, WHICH IS WHAT EVERY FADE IN THIS MOD IS PACED BY.
        ///
        /// <para>Every ease below used to take a fixed fraction of the remaining distance PER
        /// CALL, and every comment beside one converted that to seconds at sixty frames a second,
        /// which is a machine and not a unit. The same mistake was found and fixed once already,
        /// in the render-scale controller, where the frame cap being lifted made a three second
        /// settling hold last half a second. The fades were never converted with it.</para>
        ///
        /// <para>Uncapped, this mod fades between three and seven times too fast, and a fade that
        /// fast is a pop. Reported from outside with a video: cloud shadows, the lighting and the
        /// sun shafts on the ground all flickering across a map transition, on a machine running
        /// a mod that removes the sixty frame cap. Nobody at sixty frames a second ever saw it,
        /// which is exactly why it survived this long.</para>
        ///
        /// <para>Clamped at both ends. The ceiling matters: a load screen or an alt-tab hands back
        /// an enormous delta, and letting that through would snap every fade to its target in one
        /// step, which is the popping this whole family exists to prevent. Three frames' worth is
        /// as much as any one step may take.</para>
        /// </summary>
        private static double _easeSeconds = 1.0 / 60.0;
        /// <summary>When this screen last ran <see cref="Apply"/>, by screen id.
        ///
        /// <para>PER SCREEN, because <see cref="Apply"/> runs once per screen per frame. A single
        /// stamp measured the gap between CALLS, so in split screen the second screen saw the
        /// millisecond or two since the first screen's Apply rather than the time since its own
        /// last frame: clamped to the floor, every fade on that screen stepped at a tenth to a
        /// sixteenth of the first screen's speed. The fix for fades running too fast when the
        /// frame cap is lifted had quietly made the mirror of it on anyone playing in split
        /// screen, where a fade can take ten seconds to arrive.</para></summary>
        private static readonly Dictionary<int, long> _easeStampByScreen = [];
        private const double EaseSecondsFloor = 1.0 / 1000.0;
        private const double EaseSecondsCeiling = 3.0 / 60.0;
        private const double EaseSecondsDefault = 1.0 / 60.0;

        /// <summary>Read the clock once for the frame. Called at the top of <see cref="Apply"/>,
        /// so every ease in the frame that follows steps by the same amount. Asking per ease would
        /// give the first one the whole frame and the other thirty nothing at all.</summary>
        private static void StampEaseClock()
        {
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            int screenId = StardewModdingAPI.Context.ScreenId;
            if (_easeStampByScreen.TryGetValue(screenId, out long previous))
            {
                double seconds = (now - previous) / (double)System.Diagnostics.Stopwatch.Frequency;
                _easeSeconds = Math.Clamp(seconds, EaseSecondsFloor, EaseSecondsCeiling);
            }
            else
                // A screen's first frame has nothing to measure, and the other screen's gap is not
                // an answer for it: one frame at sixty is the honest guess until it has its own.
                _easeSeconds = EaseSecondsDefault;
            _easeStampByScreen[screenId] = now;
        }

        /// <summary>Drop a departed screen's ease clock, so a screen id that comes back later
        /// starts over rather than measuring against whenever its predecessor last drew.</summary>
        private static void ForgetEaseClock(int screenId) => _easeStampByScreen.Remove(screenId);

        /// <summary>How much of the distance to the target SURVIVES one frame, for a rate that was
        /// written as a per-frame fraction at sixty frames a second. At exactly sixty this returns
        /// <c>1 - rate</c> and every ease behaves as it always has, to the bit.</summary>
        private static float EaseKeep(float rate) => (float)Math.Pow(1.0 - rate, _easeSeconds * 60.0);

        /// <summary>One ease-in step (~0.5 s to full, at any frame rate).</summary>
        private static float Ease01(float value) => Determinism.Frozen ? 1f
            : value >= 0.999f ? 1f : Math.Min(1f, 1f - (1f - value) * EaseKeep(0.10f));


        /// <summary>One ease-OUT step, the mirror of <see cref="Ease01"/> (~0.5 s to gone).
        /// House rule: no effect may ever pop - if something changes, it fades. Every presence
        /// used to ease IN and then get slammed to 0 the frame its stage stopped qualifying,
        /// so switching an effect off, stepping indoors, or walking away from water cut
        /// instantly. A stage keeps rendering while its presence decays, and only leaves the
        /// list once it is actually invisible.</summary>
        private static float Ease0(float value) => Determinism.Frozen ? 0f
            : value <= 0.004f ? 0f : value * EaseKeep(0.10f);

        /// <summary>One eased step of <paramref name="v"/> toward <paramref name="target"/>. The
        /// pattern was written out by hand at seven call sites; freeze mode has to land on the
        /// target at every one of them, so they share a step now.</summary>
        private static void Approach(ref float value, float target, float rate) =>
            value = Determinism.Settle(target + (value - target) * EaseKeep(rate), target);

        /// <summary>The same step for a direction or a colour. Written out at five call sites as a
        /// Lerp with a per-frame fraction, which is a machine rather than a unit: at an uncapped
        /// frame rate those five arrive between three and seven times too fast, and a fade that
        /// fast is the pop this family exists to prevent.</summary>
        private static void Approach(ref Vector2 value, Vector2 target, float rate) =>
            value = Determinism.Settle(target + (value - target) * EaseKeep(rate), target);

        private static void Approach(ref Vector3 value, Vector3 target, float rate) =>
            value = Determinism.Settle(target + (value - target) * EaseKeep(rate), target);

        /// <summary>One eased step toward a target, RETURNED rather than assigned, for the call
        /// sites that hand the result to Determinism.Settle themselves. Same clock as Approach.</summary>
        private static float EasedToward(float value, float target, float rate)
            => target + (value - target) * EaseKeep(rate);

        private static Vector3 EasedToward(Vector3 value, Vector3 target, float rate)
            => target + (value - target) * EaseKeep(rate);

        /// <summary>How fast a room's own eases travel: the exposure it settles at, the colour of
        /// its windows, its saturation, the daylight through the glass. Slow on purpose, because
        /// they are whole-room changes a player walks into. A per-frame fraction at sixty.</summary>
        private const float RoomEaseRate = 0.03f;

        /// <summary>How fast the sun shafts take a new strength, direction and colour. Every gate
        /// on them is a hard flip (rain starting, the toggle, a warp) and a hard flip on a
        /// whole-screen effect is a pop, so all three ease together over about a second.</summary>
        private const float ShaftEaseRate = 0.05f;

        /// <summary>One step of a ramp that climbs by a fixed amount per frame rather than by a
        /// fraction of what is left: the whole stack fading in when the mod is switched on. Same
        /// unit problem, same answer - the step is what it was at sixty frames a second.</summary>
        private static float RampTo1(float value, float perFrameAtSixty) =>
            Determinism.Settle(Math.Min(1f, value + perFrameAtSixty * (float)(_easeSeconds * 60.0)), 1f);

        /// <summary>The same ramp, down.</summary>
        private static float RampTo0(float value, float perFrameAtSixty) =>
            Determinism.Settle(Math.Max(0f, value - perFrameAtSixty * (float)(_easeSeconds * 60.0)), 0f);

        /// <summary>
        /// An overnight event that paints the whole screen itself, over the world.
        ///
        /// <para>The plane that drops the mystery boxes (QiPlaneEvent) and the sound in the night
        /// (SoundInTheNightEvent) are drawn into the world frame after the world, starting with an
        /// opaque rectangle the size of the screen: the night sky and the plane, or plain black.
        /// Under that rectangle the world is still the farmhouse the player went to sleep in, and
        /// every pass of ours still read the farmhouse (its lamps, walls, windows and the relief of
        /// its furniture) and laid what it found over the event's picture, which is the
        /// colourless impression of the house in the middle of the screen reported on Nexus
        /// (Mokayogi). While one of these is up the stack leaves the picture as the game draws it.
        /// Not <c>Game1.eventUp</c>: a cutscene is drawn in the world and keeps every effect. The
        /// other overnight events (the fairy, the witch, a birth, a question) show the real
        /// location or a dialogue box, and keep them too.</para>
        /// </summary>
        private static bool FarmEventPaintsTheScreen
            => Game1.farmEvent is StardewValley.Events.QiPlaneEvent or StardewValley.Events.SoundInTheNightEvent;

        /// <summary>How fast the stack leaves when such an event starts: four frames. It opens out
        /// of the sleep's black, so there is nothing on screen yet for the change to pop against,
        /// and at the master's own fade-in pace the house would show through for most of a second.</summary>
        private const float MasterFadeOutUnderFarmEvent = 0.25f;

        /// <summary>Presence threshold below which a stage is genuinely invisible and may be
        /// dropped from the frame's stage list.</summary>
        private const float FadeGone = 0.004f;

        /// <summary>Hoed dirt in the location, watered or not, and where it lies: the answer to
        /// "is there anything for the watered-soil sheen to find here" without a walk in game.</summary>
        private static string DescribeHoedDirt()
        {
            GameLocation? location = Game1.currentLocation;
            if (location?.terrainFeatures == null)
                return "";
            int hoed = 0, watered = 0, minX = int.MaxValue, minY = int.MaxValue, maxX = int.MinValue, maxY = int.MinValue;
            foreach (var pair in location.terrainFeatures.Pairs)
            {
                if (pair.Value is not StardewValley.TerrainFeatures.HoeDirt dirt)
                    continue;
                hoed++;
                if (dirt.state.Value == 1) watered++;
                minX = Math.Min(minX, (int)pair.Key.X); maxX = Math.Max(maxX, (int)pair.Key.X);
                minY = Math.Min(minY, (int)pair.Key.Y); maxY = Math.Max(maxY, (int)pair.Key.Y);
            }
            return hoed == 0 ? "hoed dirt in location: none" : $"hoed dirt in location: {hoed} ({watered} watered) tiles x {minX}-{maxX} y {minY}-{maxY}";
        }
        /// <summary>Whether this session has already written one post-process failure out in full.</summary>
        private bool _loggedPostProcessFailure;
        /// <summary>Frames in a row each stage has thrown, and the stages stood down for the
        /// rest of the game because they kept on throwing.</summary>
        private readonly int[] _stageFailuresInARow = new int[_stageNames.Length];
        private readonly bool[] _stageStoodDown = new bool[_stageNames.Length];
        private const int StageFailuresBeforeStandingDown = 30;

        /// <summary>
        /// One stage threw. Its input goes on to the next stage unchanged, so the rest of the chain
        /// still reaches the screen: before, the whole chain fell over with it, and on a phone whose
        /// driver refused the water shader the player lost the grade, the clouds and the tilt-shift
        /// every time a pond came into view (AAAY12). After half a second of failing every frame the
        /// stage is stood down until the game restarts, said once in the log with the full exception.
        /// </summary>
        private void PassOverFailedStage(SpriteBatch spriteBatch, Texture2D input, RenderTarget2D destination, int stageNameIndex, Exception exception)
        {
            string name = _stageNames[stageNameIndex];
            if (_stageFailuresInARow[stageNameIndex] == 0)
                _monitor.LogOnce($"The {name} pass failed and is passed over: {exception}", LogLevel.Error);
            if (++_stageFailuresInARow[stageNameIndex] >= StageFailuresBeforeStandingDown && !_stageStoodDown[stageNameIndex])
            {
                _stageStoodDown[stageNameIndex] = true;
                _monitor.Log($"The {name} pass failed {StageFailuresBeforeStandingDown} frames in a row and is switched off until the game "
                    + $"restarts; everything else keeps working. Last error: {exception.Message}", LogLevel.Warn);
            }
            try { spriteBatch.End(); } catch { /* the stage threw before or after its own batch */ }
            if (ReferenceEquals(input, destination))
                return;
            _device.SetRenderTarget(destination);
            spriteBatch.Begin(SpriteSortMode.Deferred, BlendState.Opaque, SamplerState.PointClamp);
            spriteBatch.Draw(input, new Rectangle(0, 0, destination.Width, destination.Height), Color.White);
            spriteBatch.End();
        }
        // Eased twin of _hasWaterInMask: water scrolling into or out of
        // the mask window must not add or remove a whole pass in one frame.
        // The field this describes lives in ScreenState now; see RenderPipeline.Screens.cs.
        private readonly Vector4[] _waterGlimmerLights = new Vector4[8];   // on-screen lights → water glimmer


        private bool _loggedOnce;
        private long _chainCostStarted;
        private double _chainCostGridsAtStart;   // grid rebuilds run INSIDE the chain; do not bill them twice
        private double _chainCostParticlesAtStart;   // so does the particle pool, for the same reason
        private int _frameCount, _appliedFrameCount, _skippedNoTargetCount, _renderTargetResizeCount;
        private readonly System.Diagnostics.Stopwatch _performanceStopwatch = new();
        private double _performanceTotalMilliseconds, _performanceMaxMilliseconds;
        // Per-builder timings (DebugLogging only): the tile-crossing grid rebuilds are the
        // prime stutter suspects, and their cost scales with the zoomed-out viewport.
        // Indices 4-6 are the full-resolution water bakes from RenderingWorld — the 1.5.0
        // perf targets — timed via their public wrappers (see BakeWaterSpriteMask et al).
        private static readonly string[] _buildNames = ["flood", "floodOcc", "occ", "water", "spriteMask", "entityRT", "sceneRT"];
        private readonly double[] _buildMilliseconds = new double[7];
        private readonly double[] _buildMaxMilliseconds = new double[7];
        // The bakes run in RenderingWorld, BEFORE Apply reads the config for the frame, so
        // they check last frame's DebugLogging instead of taking a config they don't need.
        private bool _timingOn;

        private void AccumulateBuildMilliseconds(int builderIndex, double milliseconds)
        {
            _buildMilliseconds[builderIndex] += milliseconds;
            if (milliseconds > _buildMaxMilliseconds[builderIndex]) _buildMaxMilliseconds[builderIndex] = milliseconds;
        }

        /// <summary>The grid rebuilds are always timed into the frame cost meter, one line per
        /// builder, because a hitch on entering an area is one of the two things a performance
        /// report is usually about and it lives here. The old single "grid rebuilds" line hid
        /// which of the four owned the number, which was the first question every time.</summary>
        private static readonly FrameCost.Part[] _gridCostParts =
        [
            FrameCost.Part.GridFlood, FrameCost.Part.GridFloodOccluders,
            FrameCost.Part.GridLightOccluders, FrameCost.Part.GridWaterMask,
        ];

        private bool TimedBuild(ModConfig config, int builderIndex, Func<bool> build)
        {
            long buildStart = FrameCost.Begin(_gridCostParts[builderIndex]);
            bool built = build();
            double milliseconds = FrameCost.End(_gridCostParts[builderIndex], buildStart);
            if (config.DebugLogging) AccumulateBuildMilliseconds(builderIndex, milliseconds);
            return built;
        }

        // Per-stage timings (DebugLogging only): CPU submission cost per full-screen pass plus
        // how many frames each pass actually ran — the pass-count number the 1.5.0 work is
        // judged against. GPU fill cost doesn't show here (measure that as FPS A/B); what this
        // pins down is WHICH passes ran and what their draw-call setup costs.
        // Slot 4 was "rays" until the sun shafts moved inside the flood pass and their stage was
        // deleted with its shader, leaving a name nothing could ever print. The building shadow
        // needed one: it borrows the cloud shadow's effect (see RenderBuildingShadow) and was
        // registered under the cloud's name, so the report said the cloud pass ran twice a frame
        // when it ran once and the building shadow ran once. A pass nobody can name is a pass
        // nobody can measure.
        private static readonly string[] _stageNames = ["flood", "lighting", "water", "cloud", "building", "bloom", "fog", "grade", "tilt", "finish", "tail", "wet", "snow"];
        /// <summary>How many pass slots the GPU timer has to reserve. Read by GpuTimer rather
        /// than copied into it: the copy was wrong by one for long enough that the last pass
        /// never reported a GPU figure.</summary>
        internal static int StageNameCount => _stageNames.Length;
        private readonly double[] _stageMilliseconds = new double[_stageNames.Length];
        private readonly double[] _stageMaxMilliseconds = new double[_stageNames.Length];
        private readonly int[] _stageRunFrames = new int[_stageNames.Length];
        private readonly List<int> _stageNameIndices = [];
        private long _stageCountTotal;
        private int _lastScaledWidth, _lastScaledHeight;   // what the chain actually ran at

        // GPU wall-clock probe (DebugLogging only). Everything else here times CPU submission,
        // which says nothing about the fill rate that actually bounds this mod: the driver
        // queues our draws and returns immediately. Shrinking the finished frame to a single
        // texel and reading it back blocks until the GPU drains its queue, so this at least
        // touches real GPU work.
        //
        // What it is NOT: the frame's total GPU time. Stardew runs a fixed 60 fps timestep, so
        // on a machine with headroom the GPU has already finished most of the frame before we
        // ask, and the reading is the leftover tail (~0.5 ms here regardless of settings).
        // Treat the absolute number as a floor, not a cost. To measure what a setting actually
        // costs, use the benchmark, which takes the SLOPE across repeated chains instead
        // (see RenderPipeline.Bench.cs).
        /// <summary>Armed by `radiance_gpu` — off by default because it stalls every frame.</summary>
        internal static bool GpuProbe;
        private RenderTarget2D? _gpuProbeRenderTarget;
        private readonly Color[] _gpuProbePixel = new Color[1];
        private double _gpuProbeTotalMilliseconds, _gpuProbeMaxMilliseconds;
        private int _gpuProbeFrames;

        private double ProbeGpuTime(SpriteBatch spriteBatch, RenderTarget2D target)
        {
            double milliseconds = 0;
            try
            {
                _gpuProbeRenderTarget ??= VramTally.Track(new RenderTarget2D(_device, 1, 1, false, target.Format, DepthFormat.None), "gain probe");
                long buildStart = System.Diagnostics.Stopwatch.GetTimestamp();
                _device.SetRenderTarget(_gpuProbeRenderTarget);
                spriteBatch.Begin(SpriteSortMode.Deferred, BlendState.Opaque, SamplerState.LinearClamp);
                spriteBatch.Draw(target, new Rectangle(0, 0, 1, 1), Color.White);
                spriteBatch.End();
                _gpuProbeRenderTarget.GetData(_gpuProbePixel);   // stalls until the GPU catches up
                milliseconds = (System.Diagnostics.Stopwatch.GetTimestamp() - buildStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                _gpuProbeTotalMilliseconds += milliseconds;
                if (milliseconds > _gpuProbeMaxMilliseconds) _gpuProbeMaxMilliseconds = milliseconds;
                _gpuProbeFrames++;
            }
            catch { /* a probe must never cost the player their frame */ }
            finally { try { _device.SetRenderTarget(target); } catch (Exception exception) { QuietFailures.Note("gpu probe: binding the target back", exception); } }
            return milliseconds;
        }

        // GAIN PROBE. The brightness-step hunt established one thing above all others: the number
        // that matters is out/scene, the gain our whole chain applies, measured while the scene
        // itself holds still. A 20% swing in that with the scene unchanged is what proves a step
        // belongs to us rather than to the picture. Reading code and reasoning about it was wrong
        // seven times running; this was right the first time.
        //
        // Deliberately only TWO readbacks, not one per stage. "Does it still happen, and how big"
        // is answered by the ends alone, and the per-stage version costs a stall per stage. Reach
        // for the expensive one only once the cheap one says there is still something to find.
        /// <summary>Armed by the dev harness only: two readbacks a frame, each a pipeline stall. A
        /// property rather than a field because the only writer is DevMenu.local.cs, which Release
        /// leaves out, and a field nothing assigns is a compiler warning in every Release build.</summary>
        internal static bool GainProbe { get; set; }
        internal static float ProbeSceneMean, ProbeOutMean;
        /// <summary>The BINARY gates, sampled the same frame as the gain. A stage joining or
        /// leaving the chain, or a readiness flag flipping, changes the picture in one frame with
        /// no fade to hide it - which is what a "step" is. Logging them beside the gain turns
        /// "something jumped" into "this flag flipped on that frame".</summary>
        internal static string ProbeGates = "";

        /// <summary>
        /// What the chain is actually doing right now, as opposed to what the config asks for.
        /// Every stage can be enabled and still contribute nothing: no water on screen, no lights,
        /// rays faded out, occluders not baked yet. "Effect X is not showing" is unanswerable
        /// without this, and it is the report we have historically had to guess at.
        /// </summary>
        /// <summary>Every setting that decides whether the world can look soft, on one line: the
        /// six blur reports of September 2026 each needed a round trip to learn one of these.</summary>
        private string DescribeSharpness()
        {
            ModConfig? configOfFrame = _lastConfig;
            float zoom = Game1.options?.zoomLevel ?? 1f;
            float uiScale = Game1.options?.uiScale ?? 1f;
            if (configOfFrame == null)
                return $"    sharpness: game zoom {zoom:P0}, ui scale {uiScale:P0} (no frame drawn yet)";
            string smoothArt = configOfFrame.SheetUpscaleEnabled ? configOfFrame.SheetUpscaleStyle.ToString() : "off";
            return $"    sharpness: game zoom {zoom:P0}, ui scale {uiScale:P0}, render scale {configOfFrame.RenderScale:0.00}"
                 + $"{(configOfFrame.RenderScaleAuto ? " (auto)" : "")}, perf preset {configOfFrame.ActivePerfPreset?.ToString() ?? "none"}, look {configOfFrame.ActivePreset},"
                 + $" smooth art {smoothArt}, relief {(configOfFrame.SpriteReliefEnabled ? "on" : "off")},"
                 + $" tilt-shift {(configOfFrame.TiltShiftEnabled ? "on" : "off")}, chromatic aberration {(configOfFrame.ChromaticAberrationEnabled ? "on" : "off")}"
                 + System.Environment.NewLine + SheetUpscaler.DescribeSoftSprites();
        }

        /// <summary>The relief pass, and which sheets it gave a bevel to last frame. A map's own
        /// tilesheet is meant to stay flat; one that shows up here is one the pass did not recognise,
        /// and every tile drawn from it wears an edge it should not.</summary>
        private string DescribeRelief()
        {
            if (_reliefEase <= FadeGone)
                return "    relief: off";
            var names = _bevelledSheetsLastFrame;
            string list = names.Count == 0 ? "none" : string.Join(", ", names.Take(10)) + (names.Count > 10 ? $" and {names.Count - 10} more" : "");
            string road = ReliefVertexRoad && _reliefVertexPath != null
                ? $"our own vertices ({_reliefVertexPath.SpritesLastFrame} sprites, {_reliefVertexPath.SheetsLastFrame} sheets, "
                  + $"{_reliefVertexPath.DrawsLastFrame} draws{(_reliefVertexPath.ClosedBecause.Length > 0 ? ", last refusal: " + _reliefVertexPath.ClosedBecause : "")})"
                : ReliefVertexRoad ? "our own vertices (nothing drawn yet)" : "the SpriteBatch";
            return $"    relief: presence {_reliefEase:F2}, road {road}, sheets bevelled last frame {names.Count}: {list}";
        }

        internal string DescribeStageState()
        {
            var report = new System.Text.StringBuilder();
            report.AppendLine($"frame {_frameWidth}x{_frameHeight}, effects computed at {_lastScaledWidth}x{_lastScaledHeight}");
            report.AppendLine($"ready: occluders={_isFloodOcclusionReady} shadows={_shadowsReady} waterOnScreen={_hasWaterInMask} "
                        + $"lights={_lightCount} meteredExposure={_meteredExposure:F3}");
            report.AppendLine($"    presence: flood={_fadeFlood:F3} water={_fadeWater:F3} cloud={_fadeCloud:F3} tilt={_fadeTilt:F3} building={_fadeBuildingShadow:F3} master={_masterFade:F3}");
            report.AppendLine($"    sun shafts: strength={_reportedShaftStrength:F3} dir=({_reportedShaftDirection.X:F2},{_reportedShaftDirection.Y:F2}) "
                        + $"(0 = a gate closed: sun source off, indoors, or no sun)");
            report.AppendLine($"    lamp shafts: strength={_reportedLampShaftStrength:F3} presence={_godRayAmount:F2} "
                        + $"(0 = switched off, flood lighting off, overcast outdoors, or still fading)");
            // A fade at 0 means the stage is listed but contributing nothing this frame, which
            // looks identical to "switched off" from the outside and is not the same problem.
            // The GI model in words, in the file a player attaches to a report. The caption in
            // radiance_debug flood says the same thing, but that needs a keyboard and a console,
            // which is exactly what the platforms we hear the least from do not have.
            report.AppendLine($"    GI: {(_cascades.Refused ? $"cascades refused by this device ({_cascades.RefusedReason})" : _cascades.LastReport)}");
            report.AppendLine($"    GI model in use: {(_lastCascadesInUse ? "cascades" : "flood, one texel per tile")}"
                        + (_lastConfig != null ? $" (setting: {_lastConfig.FloodGiModel})" : ""));
            report.AppendLine(DescribeSharpness());
            report.AppendLine("    " + DescribeAutoScale().Replace("\n", "\n    "));
            report.AppendLine(DescribeRelief());
            // Whether the guard that keeps a sheet from being handed this mod's linear sampler is
            // running: a report that says OFF or "not installed" next to a soft mailbox is the whole
            // diagnosis (see TextureUnitGuard).
            if (TextureBindRepair.ReplacedBy.Length > 0)
                report.AppendLine($"    texture bind: replaced by {TextureBindRepair.ReplacedBy}, the real bind runs after it ({TextureBindRepair.BindCallsPerBind} calls per bind)");
            report.AppendLine($"    texture unit guard: {(TextureUnitGuard.Installed ? (TextureUnitGuard.Enabled ? "on" : "OFF (radiance_unitguard on)") : "NOT INSTALLED, see the startup log")}, {TextureUnitGuard.Rebinds} slot(s) rebound this session");
            report.AppendLine($"    sampler slots walked per draw call: {(TextureUnitGuard.SamplerSlotCap > 0 ? TextureUnitGuard.SamplerSlotCap.ToString() : "all")} of {TextureUnitGuard.SamplerSlots} the driver reports (radiance_samplerslots)");
            report.AppendLine("presence (0 = contributing nothing this frame):");
            report.AppendLine($"    water={_fadeWater:F2} flood={_fadeFlood:F2} lighting={_fadeLighting:F2} "
                        + $"cloud={_fadeCloud:F2} tilt={_fadeTilt:F2} godRays={_godRayAmount:F2}");
            report.AppendLine($"    fogDay={_fogDayAmount:F2} fogMist={_fogMistAmount:F2} cloudWeather={_cloudWeatherAmount:F2} "
                        + $"master={_masterFade:F2}");
            report.AppendLine($"    snowGlint={_snowGlintEase:F2} (season={LocalSky.Season} outdoors={Game1.currentLocation?.IsOutdoors} "
                        + $"snowing={Game1.currentLocation?.IsSnowingHere()} raining={Game1.currentLocation?.IsRainingHere()} night={NightFactorNow():F2})");
            report.AppendLine($"    wateredSoil={_wateredSparkleEase:F2} tilesDrawn={WateredSoilSparkle.TilesDrawnLastFrame} {DescribeHoedDirt()}");
            report.AppendLine($"    waterGlitter={_glitterPathEase:F2} sunAxis=({_glitterSunAxis.X:F2},{_glitterSunAxis.Y:F2}) (dial {_lastConfig?.WaterGlitterPath ?? 0f:F2})");
            report.AppendLine($"    wakeRings={_wakeRingsLive} live of {WakeRingSlots}, {_wakeRingMakers.Count} thing(s) in the water (dial {_lastConfig?.WaterWakeRings ?? 0f:F2}): {DescribeWakeRingMakers()}");
            report.AppendLine($"    fishSpot={DescribeFishSpot()} (dial {_lastConfig?.WaterFishSpotRings ?? 0f:F2})");
            report.AppendLine($"    wind={DescribeWaterWind()} (dial {_lastConfig?.WaterWind ?? 0f:F2})");
            report.AppendLine($"    current={DescribeWaterCurrent()}");
            if (_lastConfig != null)
                report.AppendLine($"    glass={DescribeGlass(_lastConfig)}");
            // A shader that failed to load leaves its stage silently doing nothing, which reads to
            // the player as "the mod is not working" with no error anywhere they would look.
            var missing = new List<string>();
            void Check(string name, Effect? effect) { if (effect == null) missing.Add(name); }
            Check("bloom", _bloom); Check("colorgrade", _colorGrade);
            Check("fog", _fogEffect); Check("cloudshadow", _cloudShadow); Check("tiltshift", _tiltShift);
            Check("water", _water); Check("floodlight", _floodEffect); Check("cascades", _cascadesEffect); Check("normals", _normalsEffect); Check("finishing", _finishing);
            Check("lighting", _lighting); Check("tail", _tail); Check("upscale", _upscale);
            report.AppendLine(missing.Count == 0
                ? "shaders: all loaded"
                : "shaders: FAILED TO LOAD -> " + string.Join(", ", missing));
            // Mask staleness explains water that lags a step behind the world.
            report.AppendLine($"water mask: origin tile ({_lastWaterTileX},{_lastWaterTileY}) epoch {MaskEpoch} "
                        + $"rebuildInFlight={_pendingWaterMaskJob != null}");
            report.AppendLine($"labels: {(LabelStore.Instance == null ? "NOT LOADED (every water verdict falls back to the game's own data)" : $"loaded, v{LabelStore.Instance.Version}")}");
            // Which file painted which sheet. A report saying one mod's water is wrong is only
            // actionable if it names the pack that painted it.
            if (LabelStore.Instance != null)
                report.AppendLine($"label sources: {LabelStore.Instance.DescribeSources()}");
            report.AppendLine(LookPacks.Notes.Count == 0
                ? $"looks from other mods: none ({LookPacks.FileName} found in no mod)"
                : $"looks from other mods: {string.Join("; ", LookPacks.Notes)}");
            // "My reflections are missing" and "I am running an art mod this has no labels for"
            // are the same sentence, and nobody should be expected to work that out unaided.
            // Variants that actually matched. Worth a line of its own: a variant that never
            // matches anything looks exactly like one that was never installed, and the two want
            // very different answers.
            if (LabelStore.Instance is { } store && store.VariantHits.Count > 0)
            {
                foreach (var hit in store.VariantHits)
                    report.AppendLine($"labels from a variant: {hit.Value} tile(s) here used labels painted for "
                                + $"\"{hit.Key}\" rather than the shipped ones, because that is the art loaded.");
            }
            if (LabelStore.Instance is { } following && following.FollowedByPack.Count > 0)
            {
                foreach (var followed in following.FollowedByPack)
                    report.AppendLine($"labels that followed a pack: {followed.Value} tile(s) here are painted by "
                                + $"{followed.Key} in a picture no painted label names (another season, weather or "
                                + "palette), and took the label painted for that pack's art rather than the base game's.");
                if (following.FollowedBeneathAnotherPack > 0)
                    report.AppendLine($"    {following.FollowedBeneathAnotherPack} of them were painted over by another pack "
                                    + "(a recolour or a language pack) and followed the pack underneath, whose layout it is.");
            }
            else if (LabelStore.Instance != null)
                report.AppendLine($"labels that followed a pack: none here (Content Patcher "
                                + $"{(ContentPatcherArtOwners.Available ? "readable" : "not readable")}, "
                                + $"{ContentPatcherArtOwners.Lookups} tile(s) asked about, "
                                + (ContentPatcherArtOwners.NamedPacks.Count == 0
                                    ? "no pack named"
                                    : "named " + string.Join(", ", ContentPatcherArtOwners.NamedPacks.Select(named => $"{named.Key} x{named.Value}"))
                                      + " but no painted label lists it")
                                + (ContentPatcherArtOwners.FirstUnclaimed is { } unclaimed ? $"; first unclaimed: {unclaimed}" : "")
                                + (LabelStore.Instance.FirstNamedButUnlisted is { } unlisted ? $"; first unlisted: {unlisted}" : "")
                                + ").");
            if (LabelStore.Instance is { ArtBoundLabelsRefusedForChangedArt: > 0 } guarded)
            {
                report.AppendLine($"labels refused: {guarded.ArtBoundLabelsRefusedForChangedArt} tile(s) here are drawn "
                            + "from a picture their label was not painted on, so the glass in that label - the "
                            + "window panes and mirrors, which are a PLACE on the tile - was not used. A pack that "
                            + "merely repaints the sheet does not land here: labels/art-fingerprints.json lists the "
                            + "repaints beside the original. Everything else the label says was kept."); 
                // Name the suspects. Which pack actually won a given tile is not knowable from
                // here, but "these packs say they repaint this sheet" turns a number nobody can
                // act on into a list somebody can check, and it is the question a bug report
                // would otherwise cost three messages to answer.
                foreach (var refused in guarded.RefusedBySheet)
                {
                    var claims = MapArtClaims.WhoPatches(refused.Key, _modDirectory, _monitor);
                    report.AppendLine($"  {refused.Key}: {refused.Value} tile(s)"
                                + (claims.Count == 0
                                    ? " (no installed content pack says it repaints this sheet, so the art came"
                                      + " from somewhere this cannot see)"
                                    : ", repainted by: " + string.Join(", ", claims)));
                }
            }
            report.AppendLine("indoor light (windows, room level, what a lamp pool is worth):");
            report.AppendLine(DescribeIndoorLight());
            report.AppendLine(DescribeCameraKeyedCaches());
            report.AppendLine(DescribeSheetCache());
            return report.ToString().TrimEnd();
        }

        /// <summary>
        /// Whether every tilesheet this scene needs was read back once, or whether one of them is
        /// being read a tile at a time instead.
        ///
        /// <para>This is the line that would have closed the worst bug this mod has had. A map on a
        /// sheet just over the cache ceiling fell back to a GPU readback per tile and spent 43
        /// seconds in a single gather, and the player could describe it only as "the game freezes
        /// when I enter this area". Nothing in a screenshot or a SMAPI log said which sheet, or that
        /// a fallback had happened at all.</para>
        /// </summary>
        private string DescribeSheetCache()
        {
            int cached = 0, fellBack = 0;
            long pixels = 0;
            var offenders = new List<string>();
            foreach (var sheetEntry in SheetPixels.Entries)
            {
                if (sheetEntry.Value == null)
                {
                    fellBack++;
                    if (offenders.Count < 6 && !sheetEntry.Key.IsDisposed)
                        offenders.Add($"{sheetEntry.Key.Width}x{sheetEntry.Key.Height}");
                    continue;
                }
                cached++;
                pixels += sheetEntry.Value.Length;
            }
            string line = $"tilesheet cache: {cached} sheet(s) read back once, {pixels / 1_000_000.0:0.0} Mpx held";
            if (fellBack == 0)
                return line + ", none falling back";
            // Named as the problem, not as a statistic: this state is the difference between a
            // smooth entry and a multi-second freeze, and it should read that way in a report.
            return line + $"\nPROBLEM: {fellBack} sheet(s) could NOT be cached and are being read one tile at a time, "
                        + $"which is what a freeze on entering an area looks like. Sizes: {string.Join(", ", offenders)}";
        }
        private RenderTarget2D? _gainProbeRenderTarget;
        private Color[]? _gainProbePixels;

        /// <summary>Mean luminance of a target, sampled through a 32x32 downsample. Not an exact
        /// average - a thousand samples spread over the frame - but the same samples every frame,
        /// which is all a comparison needs.</summary>
        private float ProbeMean(SpriteBatch spriteBatch, Texture2D source, RenderTarget2D restore)
        {
            try
            {
                _gainProbeRenderTarget ??= VramTally.Track(new RenderTarget2D(_device, 32, 32, false, SurfaceFormat.Color, DepthFormat.None), "luminance");
                _gainProbePixels ??= new Color[32 * 32];
                _device.SetRenderTarget(_gainProbeRenderTarget);
                spriteBatch.Begin(SpriteSortMode.Deferred, BlendState.Opaque, SamplerState.LinearClamp);
                spriteBatch.Draw(source, new Rectangle(0, 0, 32, 32), Color.White);
                spriteBatch.End();
                _gainProbeRenderTarget.GetData(_gainProbePixels);
                float sum = 0f;
                for (int i = 0; i < _gainProbePixels.Length; i++)
                {
                    Color pixel = _gainProbePixels[i];
                    sum += (pixel.R * 0.299f + pixel.G * 0.587f + pixel.B * 0.114f) / 255f;
                }
                return sum / _gainProbePixels.Length;
            }
            catch { return 0f; }
            finally { try { _device.SetRenderTarget(restore); } catch (Exception exception) { QuietFailures.Note("gain probe: binding the target back", exception); } }
        }

        /// <summary>Size of the frame the GAME drew, in screen pixels — the space
        /// <see cref="Game1.GlobalToLocal"/> answers in. Anything converting a screen position
        /// into a shader UV must divide by THIS, never by the render target it is drawing to:
        /// with render scale on, the target is smaller and the two stopped being the same
        /// number. That mismatch put the player's ripple-exclusion box at twice its UV and the
        /// player rippled along with the water.</summary>
        private int _frameWidth = 1, _frameHeight = 1;

        private void AddStage(Action<SpriteBatch, Texture2D, RenderTarget2D, ModConfig> stage, int nameIndex)
        {
            if (_stageStoodDown[nameIndex])
                return;
            _stages.Add(stage);
            _stageNameIndices.Add(nameIndex);
        }
        /// <summary>True for interiors whose water is part of the level itself, not decoration:
        /// caves/mines/sewer/dungeons AND the bathhouse hot spring. These keep their water even
        /// when WaterEffectIndoors is off — that toggle is meant for house/building interiors with
        /// decorative ponds (custom home mods), not real level water like the mines or the spa.</summary>
        internal static bool HasLevelWater(GameLocation? location)
        {
            if (location == null)
                return false;
            // Ground truth first (decompiled 1.6): every vanilla interior whose water is part
            // of the level is either a known class, has the game's own waterTiles grid
            // (built only for outdoors / `indoorWater` map property / Sewer / Submarine),
            // or declares `indoorWater` itself. Class and data checks can't rot the way
            // name substrings do.
            if (location is StardewValley.Locations.MineShaft or StardewValley.Locations.VolcanoDungeon
                or StardewValley.Locations.Sewer or StardewValley.Locations.Caldera
                or StardewValley.Locations.BathHousePool or StardewValley.Locations.BoatTunnel
                or StardewValley.Locations.Submarine)
                return true;
            if (location.waterTiles != null && !location.IsOutdoors)
                return true;
            try { if (location.HasMapPropertyWithValue("indoorWater")) return true; } catch { }
            // Name fallback for MODDED caves/spas the data can't identify (their water is
            // often bare art, exactly like the vanilla bathhouse pool).
            string locationName = location.Name ?? "";
            string typeName = location.GetType().Name;
            static bool NameContains(string text, string fragment) => text.IndexOf(fragment, StringComparison.OrdinalIgnoreCase) >= 0;
            return NameContains(locationName, "Mine") || NameContains(locationName, "Cave") || NameContains(locationName, "Volcano") || NameContains(locationName, "Dungeon")
                || NameContains(locationName, "Sewer") || NameContains(locationName, "Caldera") || NameContains(locationName, "Swamp") || NameContains(locationName, "BugLand")
                || NameContains(locationName, "Submarine") || NameContains(locationName, "Tunnel") || NameContains(locationName, "Grotto")
                || NameContains(locationName, "BathHouse") || NameContains(locationName, "Spa") || NameContains(locationName, "HotSpring") || NameContains(locationName, "Bath")
                || NameContains(typeName, "Mine") || NameContains(typeName, "Volcano") || NameContains(typeName, "Dungeon");
        }

        /// <summary>Whether the water effect should run in this location. Outdoors and real level
        /// water (see <see cref="HasLevelWater"/>) always qualify; building interiors qualify only
        /// when the global indoor toggle is on AND the player hasn't opted this room out from the
        /// tuner. Single source of truth shared by the render gate and the FreezeGameWater gate.</summary>
        internal static bool WaterAllowedIn(GameLocation? location, ModConfig config)
        {
            if (location == null || location.IsOutdoors || HasLevelWater(location))
                return true;
            return config.WaterEffectIndoors
                && !config.WaterDisabledLocations.Contains(location.NameOrUniqueName);
        }

        /// <summary>What the window, emissive and window-pane walks may spend between them this
        /// frame. One object, so three rebuilds coming due together cost one slice.</summary>
        private readonly MapScanBudget _mapScanBudget = new();

        /// <summary>How much of the master fade-in (<c>_masterFade</c>, per screen) one frame at sixty carries: about four
        /// tenths of a second from switched on to fully there.</summary>
        private const float MasterFadeInPerFrame = 0.045f;

        // Reused per-frame stage list + cached stage delegates (see Apply).
        private readonly List<Action<SpriteBatch, Texture2D, RenderTarget2D, ModConfig>> _stages = [];
        private Action<SpriteBatch, Texture2D, RenderTarget2D, ModConfig>?
            _lightingStageDelegate, _waterStageDelegate, _cloudShadowStageDelegate, _buildingShadowStageDelegate, _bloomStageDelegate, _fogStageDelegate, _colorGradeStageDelegate, _tiltShiftStageDelegate, _finishingStageDelegate, _floodStageDelegate, _tailStageDelegate;

        /// <summary>Scratch for the two per-frame "what is bound right now" queries in
        /// <see cref="Apply"/>. The parameterless GetRenderTargets() allocates a fresh array on
        /// every call, which at two calls per frame is steady garbage for a question whose answer
        /// is almost always one element. Sized for the most targets MonoGame can bind at once.
        /// Only Apply may use it: every other call site keeps its array alive to rebind later,
        /// and those can nest.</summary>
        private readonly RenderTargetBinding[] _boundTargetScratch = new RenderTargetBinding[4];

        /// <summary>The render target currently bound, without allocating, or null when the
        /// backbuffer (or anything that is not a RenderTarget2D) is bound.</summary>
        private RenderTarget2D? CurrentlyBoundTarget()
        {
            int count = _device.RenderTargetCount;
            if (count <= 0 || count > _boundTargetScratch.Length)
                return null;
            _device.GetRenderTargets(_boundTargetScratch);
            return _boundTargetScratch[0].RenderTarget as RenderTarget2D;
        }

        // Flood-propagation GI lightmap (see FloodLightmap.cs).
        private Effect? _floodEffect;
        // Not readonly: in split screen each camera keeps its own grid, and this holds
        // whichever screen's turn it currently is (see RenderPipeline.Screens.cs).
        // The field this describes lives in ScreenState now; see RenderPipeline.Screens.cs.
        // Radiance cascades: the same lightmap computed on the GPU (see RadianceCascades.cs), per
        // screen like the flood grid. The blend is the cross-fade between the two models' maps,
        // eased in BuildStageList; the ready flag says the cascades' texture is fit to read.
        private Effect? _cascadesEffect;
        // Sprite relief: the sheet normal maps and the buffer this frame's recorded world draw
        // is replayed into with them (see SpriteDrawRecorder, SheetNormalCache). Shared by the
        // screens - each replays before its own chain reads it.
        private Effect? _normalsEffect;
        private readonly SheetDerivedCache _sheetNormals;

        /// <summary>Set for the one call into the normals cache that is about to bake a map's own
        /// tilesheet: both strengths go to zero, so the map comes out as a FLAT normal carrying the
        /// art's own alpha. It still covers what stands behind it (which skipping the draw did not:
        /// a farmer walking behind a building showed their bevelled outline through the wall), and
        /// it wears no bevel of its own (which a real bake did: at a cell's border the Sobel reads
        /// the next cell of the sheet, and every drawn tile got a hard seam).</summary>
        private bool _bakeSheetFlat;
        /// <summary>The three ways one sheet's normal map can be baked, and therefore three cache
        /// keys. They shared two before, and a sheet baked under the wrong one kept answering for
        /// the right one until the relief was switched off and on again.</summary>
        private const int NormalBakeBevelled = 0;
        private const int NormalBakeMirrored = 1;
        private const int NormalBakeFlat = 2;
        /// <summary>A one-texel flat normal (straight up, opaque) for sprites with no map.</summary>
        private Texture2D? _flatNormalTexture;
        /// <summary>The texture-sorted relief replay's effect (reliefreplay.fx): depth from the tint, alpha test.</summary>
        private Effect? _reliefReplayEffect;
        private SpriteBatch? _normalSpriteBatch;
        // Where the camera was when the sprite-normal buffer was last drawn. The buffer
        // is screen space, so a frame that cannot redraw it may only reuse it from the same view.
        // The field this describes lives in ScreenState now; see RenderPipeline.Screens.cs.
        private int _normalPassDrawn;

        // Metered auto-exposure: average the scene each frame (downsampled to a
        // tiny RT, read back a frame late so there's no GPU stall) and ease the
        // exposure toward a target so bright scenes (sand/snow/rooms) dim smoothly.
        // Whose light the meter is currently exposed for. A new one means arrive
        // already exposed rather than easing in from the last place's reading.
        // The field this describes lives in ScreenState now; see RenderPipeline.Screens.cs.

        // Eased exposure multiplier from the metering above. It scales the WHOLE frame,
        // which makes it the first suspect whenever the picture brightens or dims on its own —
        // captures record it (see RenderPipeline.Dump.cs) and freeze mode pins it at neutral.
        // The field this describes lives in ScreenState now; see RenderPipeline.Screens.cs.

        /// <summary>How long the morning fog takes to lift, in game minutes, ending at the lift hour.</summary>
        private const float MorningFogLiftMinutes = 90f;

        /// <summary>How much of the day fog is left at this time of day: all of it unless the fog is
        /// set to the morning only, and then all of it until an hour and a half before the lift
        /// hour, eased to nothing by it. Read off the continuous clock, so it thins a little every
        /// frame rather than stepping every ten game minutes.</summary>
        private static float MorningFogLeft(ModConfig config)
        {
            if (!config.FogMorningOnly)
                return 1f;
            float liftedBy = config.FogMorningLiftHour * 60f;
            float lifting = MathHelper.Clamp((GameClock.MinutesNow() - (liftedBy - MorningFogLiftMinutes)) / MorningFogLiftMinutes, 0f, 1f);
            return 1f - MathHelper.SmoothStep(0f, 1f, lifting);
        }

        public RenderPipeline(GraphicsDevice device, IMonitor monitor, string modDirectory)
        {
            Current = this;
            _device = device;
            _monitor = monitor;
            _modDirectory = modDirectory;
            _sheetNormals = new SheetDerivedCache("sheet normal maps", 192L * 1024 * 1024, 64L * 1024 * 1024, 1, 6, "Normals",
                (effect, sheet, variant) =>
                {
                    // Read from the variant, which is the cache's KEY, rather than from a field set
                    // beside the call: a bake can be answered from the cache or made now, and the
                    // two have to agree about which bake this is or the entry is filed under a
                    // description it does not match.
                    bool flat = variant == NormalBakeFlat;
                    effect.Parameters["TexelSize"]?.SetValue(new Vector2(1f / sheet.Width, 1f / sheet.Height));
                    effect.Parameters["BevelStrength"]?.SetValue(flat ? 0f : 2.0f);
                    effect.Parameters["ReliefStrength"]?.SetValue(flat ? 0f : 0.6f);
                    effect.Parameters["FlipX"]?.SetValue(variant == NormalBakeMirrored ? 1f : 0f);
                    effect.Parameters["NeighbourBounds"]?.SetValue(new Vector4(0f, 0f, 1f, 1f));
                });
            _bloom = LoadEffect("bloom.mgfxo");
            // The player's shadow patch cuts itself against the map with this (ShadowRenderer.PlayerPatch).
            ShadowRenderer.ShadowMaskEffect = LoadEffect("shadowmask.mgfxo");
            _colorGrade = LoadEffect("colorgrade.mgfxo");
            _fogEffect = LoadEffect("fog.mgfxo");
            _cloudShadow = LoadEffect("cloudshadow.mgfxo");
            _tiltShift = LoadEffect("tiltshift.mgfxo");
            _water = LoadEffect("water.mgfxo");
            _floodEffect = LoadEffect("floodlight.mgfxo");
            _cascadesEffect = LoadEffect("cascades.mgfxo");
            _normalsEffect = LoadEffect("normals.mgfxo");
            _reliefReplayEffect = LoadEffect("reliefreplay.mgfxo");
            SheetUpscaler.Device = device;
            SheetUpscaler.Effect = LoadEffect("sheetscale.mgfxo");
            _finishing = LoadEffect("finishing.mgfxo");
            _lighting = LoadEffect("lighting.mgfxo");
            _tail = LoadEffect("tail.mgfxo");
            // Loaded with the rest, not on the first frame the lighter soft effects are wanted:
            // reading and building a shader mid-game is a hitch, exactly when the frame is already
            // struggling (that is when When slow switches it on).
            _floodApply = LoadEffect("floodapply.mgfxo");
            _floodApplyTried = true;
            _wetEffect = LoadEffect("wet.mgfxo");
            _snowCapsEffect = LoadEffect("snowcaps.mgfxo");
            ScreenEdgeDrops.LensEffect = LoadEffect("lensdrops.mgfxo");
            _upscale = LoadEffect("upscale.mgfxo");
            ScreenZoomFilter.Effect = _upscale;
        }

        /// <summary>Load a PNG shipped in assets/. Used by the tuner for its tab icons; the
        /// pipeline owns the device and the mod folder, so it is the one place that can.</summary>
        internal Texture2D? LoadTexture(string file)
        {
            try
            {
                string path = Path.Combine(_modDirectory, "assets", file);
                if (!File.Exists(path))
                {
                    _monitor.Log($"{file} not found at {path}.", LogLevel.Trace);
                    return null;
                }
                using var stream = File.OpenRead(path);
                return Texture2D.FromStream(_device, stream);
            }
            catch (Exception exception)
            {
                _monitor.Log($"Failed to load {file}: {exception.Message}", LogLevel.Trace);
                return null;
            }
        }

        /// <summary>Load a PNG by its full path, for the files that are not ours to place.</summary>
        /// <remarks>Separate from <see cref="LoadTexture"/> rather than leaning on Path.Combine
        /// quietly discarding its first argument when the second is absolute: a reader has to know
        /// that rule to see that an absolute path even works, and a caller passing a relative one
        /// by mistake would silently read from somewhere else.</remarks>
        internal Texture2D? LoadTextureAt(string? fullPath)
        {
            try
            {
                if (string.IsNullOrEmpty(fullPath) || !File.Exists(fullPath))
                    return null;
                using var stream = File.OpenRead(fullPath);
                return Texture2D.FromStream(_device, stream);
            }
            catch (Exception exception)
            {
                _monitor.Log($"Failed to load {fullPath}: {exception.Message}", LogLevel.Trace);
                return null;
            }
        }

        /// <summary>Make the driver build every pass of an effect now, with one tiny draw per
        /// technique into a scratch target, and say whether it refused. The game's targets are put
        /// back whatever happens.</summary>
        private bool BuildsOnThisDevice(Effect effect, out string? refusal)
        {
            refusal = null;
            RenderTargetBinding[] previous = _device.GetRenderTargets();
            try
            {
                _shaderProbeTarget ??= new RenderTarget2D(_device, 1, 1, false, SurfaceFormat.Color, DepthFormat.None);
                _shaderProbePixel ??= MakeProbePixel(_device);
                _shaderProbeBatch ??= new SpriteBatch(_device);
                _device.SetRenderTarget(_shaderProbeTarget);
                EffectTechnique? before = effect.CurrentTechnique;
                foreach (EffectTechnique technique in effect.Techniques)
                {
                    effect.CurrentTechnique = technique;
                    _shaderProbeBatch.Begin(SpriteSortMode.Immediate, BlendState.Opaque, SamplerState.PointClamp,
                        DepthStencilState.None, RasterizerState.CullNone, effect);
                    _shaderProbeBatch.Draw(_shaderProbePixel, new Rectangle(0, 0, 1, 1), Color.White);
                    _shaderProbeBatch.End();
                }
                effect.CurrentTechnique = before;
                return true;
            }
            catch (Exception exception)
            {
                refusal = exception.Message;
                try { _shaderProbeBatch?.End(); } catch { /* not begun */ }
                return false;
            }
            finally
            {
                _device.SetRenderTargets(previous);
            }
        }

        private RenderTarget2D? _shaderProbeTarget;
        private Texture2D? _shaderProbePixel;
        private SpriteBatch? _shaderProbeBatch;

        private static Texture2D MakeProbePixel(GraphicsDevice device)
        {
            var pixel = new Texture2D(device, 1, 1);
            pixel.SetData([Color.White]);
            return pixel;
        }

        private Effect? LoadEffect(string file)
        {
            try
            {
                string path = Path.Combine(_modDirectory, "assets", file);
                if (File.Exists(path))
                {
                    byte[] compiled = File.ReadAllBytes(path);
                    byte[] prepared = ShaderPrecision.Prepare(compiled, _monitor);
                    var effect = new Effect(_device, prepared);
                    // On a phone every pixel shader is raised to full precision, and a driver may
                    // refuse to build the biggest ones at that precision. MonoGame only builds a
                    // shader the first time it draws, so the refusal used to surface mid-frame, the
                    // moment the effect was first needed (the water, the first time a pond came
                    // into view), and every frame after. Built here instead, once, and kept at the
                    // precision it was compiled with if full precision is refused.
                    if (!ReferenceEquals(prepared, compiled) && !BuildsOnThisDevice(effect, out string? refusal))
                    {
                        effect.Dispose();
                        effect = new Effect(_device, compiled);
                        _monitor.Log($"{file}: this phone's driver would not build it at full precision ({refusal}); "
                            + "it runs at the precision it was compiled with.", LogLevel.Warn);
                    }
                    _monitor.Log($"Loaded {file}.", LogLevel.Trace);
                    return effect;
                }
                _monitor.Log($"{file} not found at {path}; that effect is disabled.", LogLevel.Warn);
            }
            catch (Exception exception)
            {
                _monitor.Log($"Failed to load {file} (that effect is disabled): {exception.Message}", LogLevel.Warn);
            }
            return null;
        }

        /// <summary>
        /// Reload one compiled shader from the assets folder without restarting the game: the
        /// author's tool for comparing two builds of a shader on ONE frozen frame, which is the
        /// only comparison that can call them byte-identical. Two launches differ by whatever the
        /// game itself animated between them, and measured on 12/9 that drift spread a hundred
        /// pixels and more through the effect chain, which is the whole screen.
        /// </summary>
        internal string ReloadShader(string name)
        {
            Effect? loaded = LoadEffect(name + ".mgfxo");
            if (loaded == null)
                return $"{name}.mgfxo did not load; the old one stays";
            Effect? old;
            switch (name)
            {
                case "floodlight": old = _floodEffect; _floodEffect = loaded; break;
                case "bloom": old = _bloom; _bloom = loaded; break;
                case "tiltshift": old = _tiltShift; _tiltShift = loaded; break;
                case "water": old = _water; _water = loaded; break;
                case "lighting": old = _lighting; _lighting = loaded; break;
                case "fog": old = _fogEffect; _fogEffect = loaded; break;
                case "cloudshadow": old = _cloudShadow; _cloudShadow = loaded; break;
                case "colorgrade": old = _colorGrade; _colorGrade = loaded; break;
                case "finishing": old = _finishing; _finishing = loaded; break;
                case "tail": old = _tail; _tail = loaded; break;
                case "floodapply": old = _floodApply; _floodApply = loaded; break;
                case "wet": old = _wetEffect; _wetEffect = loaded; break;
                case "snowcaps": old = _snowCapsEffect; _snowCapsEffect = loaded; break;
                case "lensdrops": old = ScreenEdgeDrops.LensEffect; ScreenEdgeDrops.LensEffect = loaded; break;
                case "upscale": old = _upscale; _upscale = loaded; ScreenZoomFilter.Effect = loaded; break;
                case "cascades": old = _cascadesEffect; _cascadesEffect = loaded; break;
                case "normals": old = _normalsEffect; _normalsEffect = loaded; break;
                case "reliefreplay": old = _reliefReplayEffect; _reliefReplayEffect = loaded; break;
                case "shadowmask": old = ShadowRenderer.ShadowMaskEffect; ShadowRenderer.ShadowMaskEffect = loaded; break;
                case "sheetscale": old = SheetUpscaler.Effect; SheetUpscaler.Effect = loaded; break;
                default: loaded.Dispose(); return $"no shader named {name}";
            }
            // The parameter cache is keyed by effect instance, so the old entries are only dead
            // weight; cleared so nothing can hand back a parameter of a disposed effect.
            _effectParameterCache.Clear();
            old?.Dispose();
            return $"{name} reloaded from assets";
        }

        private bool AnyEffectActive(ModConfig config) =>
            (config.FloodLightingEnabled && _floodEffect != null)
            || (config.LightingEnabled && _lighting != null)
            || (config.CloudShadowEnabled && _cloudShadow != null)
            || (config.BloomEnabled && _bloom != null && config.BloomIntensity > 0f)
            || ((config.FogEnabled || config.FogNightMist) && _fogEffect != null)
            || ((config.ColorGradeEnabled || config.BlueLightFilter > 0.001f || config.SeasonDrift || _seasonDriftEase > FadeGone) && _colorGrade != null)
            || (config.TiltShiftEnabled && _tiltShift != null)
            || ((config.WaterEnabled || config.WaterReflection) && _water != null)
            || config.WindowReflectionEnabled || _windowReflectEase > FadeGone
            || config.ParticlesEnabled || _fadeParticles > FadeGone
            || config.WetWorldEnabled || _fadeWet > FadeGone
            || ScreenEdgeDrops.WantedNow(config)
            || ((config.VignetteEnabled || config.ChromaticAberrationEnabled) && _finishing != null)
            // Residual presence fades: switching the LAST enabled effect off used to stop the
            // whole Apply in that same frame, cutting the ~0.5 s fade-out short (the one hard
            // cut left in the no-popping audit). Stay awake until every decay ends, then the
            // early-out above makes the disabled mod truly free.
            || _fadeWater > FadeGone || _fadeCloud > FadeGone || _fadeBuildingShadow > FadeGone || _fadeLighting > FadeGone
            || _fadeFlood > FadeGone || _fadeTilt > FadeGone
            || _fogDayAmount > 0.004f || _fogMistAmount > 0.004f || _godRayAmount > 0.01f;

        /// <summary>
        /// The caches that are keyed to WHERE THE CAMERA IS, on one line. Every one of them reuses
        /// its work while the camera has not crossed a tile, which is a safe bet with one camera
        /// and a false one with two: split screen calls this pipeline once per screen per frame,
        /// from two cameras, and each call moves the origin the other call is about to test
        /// against. Read next to the screen id, this line says whether that is happening.
        /// </summary>
        internal string DescribeCameraKeyedCaches()
            => $"chainFrame={_frameWidth}x{_frameHeight} scaled={_lastScaledWidth}x{_lastScaledHeight}{(_scaledByZoom ? " (by the game zoom)" : "")} "
             + $"viewport=({Game1.viewport.X},{Game1.viewport.Y} {Game1.viewport.Width}x{Game1.viewport.Height}) "
             + $"deviceViewport=({_device.Viewport.X},{_device.Viewport.Y} {_device.Viewport.Width}x{_device.Viewport.Height}) "
             + $"waterMaskOrigin=({_lastWaterTileX},{_lastWaterTileY}) maskJobInFlight={_pendingWaterMaskJob != null} "
             + $"maskJobScreen={_pendingWaterMaskJob?.ScreenId.ToString() ?? "-"} "
             + $"occluderOrigin=({_occluderTileX},{_occluderTileY}) floodOccluderOrigin=({_floodOccluderTileX},{_floodOccluderTileY}) "
             + $"stateScreen={_activeScreenId} statesKept={_screenStates.Count} "
             + $"exposureSnaps={((uint)_activeScreenId < (uint)_exposureSnapsByScreen.Length ? _exposureSnapsByScreen[_activeScreenId] : 0)}";

        private void EnsureTargets(int width, int height, SurfaceFormat format)
        {
            width = Math.Max(1, width);
            height = Math.Max(1, height);

            if (_sceneRenderTarget != null && _sceneRenderTarget.Width == width && _sceneRenderTarget.Height == height && _sceneRenderTarget.Format == format)
                return;

            _sceneRenderTarget?.Dispose(); _fullResolutionPingA?.Dispose(); _fullResolutionPingB?.Dispose(); _halfResolutionScratchA?.Dispose(); _halfResolutionScratchB?.Dispose(); _cloudMaskKeep?.Dispose();

            _sceneRenderTarget = CreateRenderTarget(width, height, format);
            _fullResolutionPingA = CreateRenderTarget(width, height, format);
            _fullResolutionPingB = CreateRenderTarget(width, height, format);
            _halfResolutionScratchA = CreateRenderTarget(Math.Max(1, width / 2), Math.Max(1, height / 2), format);
            _halfResolutionScratchB = CreateRenderTarget(Math.Max(1, width / 2), Math.Max(1, height / 2), format);
            _cloudMaskKeep = CreateRenderTarget(Math.Max(1, width / 2), Math.Max(1, height / 2), format);
            _cloudMaskTick = int.MinValue;   // whatever the new target holds, it is not a sky
        }

        /// <summary>The scale this frame was lowered by the game's zoom rather than by the player's
        /// setting (see ChooseRenderSize); the report says so beside the frame size.</summary>
        private bool _scaledByZoom;
        /// <summary>The config the last frame ran with, for the report's sharpness line: every
        /// setting that decides whether the world can look soft, in one line a reporter pastes.</summary>
        private ModConfig? _lastConfig;
        /// <summary>Which GI model actually built the lightmap last frame. The setting says
        /// cascades; a device that refuses RGBA16F targets runs the one-texel-per-tile flood
        /// map instead, and until now only the log said so.</summary>
        private bool _lastCascadesInUse;
        /// <summary>Below this zoom the chain follows the zoom down (the buffer is near four times
        /// the window at 50%); at and above it the chain runs at the buffer's size, because the
        /// round trip it saves costs the picture more than the pixels cost the card. Measured 5/9:
        /// see ChooseRenderSize.</summary>
        private const float ZoomCouplingBelow = 0.6f;

        private int _chainIdleFrames;

        /// <summary>
        /// Hand the chain's working buffers back when the whole stack is switched off.
        ///
        /// <para>
        /// Six targets, three of them full-screen: about 25 MB at 1707x960 and more on a bigger
        /// display. They were allocated on the first frame that drew anything and then held for
        /// the session, including for a player who had turned every effect off - the same
        /// never-disposed pattern as the shadow and water pools, and the same reason it went
        /// unnoticed, which is that memory held costs no time and no timer here measures it.
        /// </para>
        ///
        /// <para>Cheap to rebuild (one allocation, no content), so the delay is short. Placed on
        /// the inactive-stack return path deliberately: that is the path a switched-off mod
        /// takes every frame, which is exactly where the release has to be able to run.</para>
        /// </summary>
        internal void ReleaseIdleChainTargets(bool wanted)
        {
            const int IdleTicksBeforeRelease = 300;       // five seconds at the game's 60 Hz tick
            if (wanted)
            {
                _chainIdleFrames = 0;
                return;
            }
            if (_sceneRenderTarget == null)
                return;
            if (++_chainIdleFrames < IdleTicksBeforeRelease)
                return;
            _chainIdleFrames = 0;
            try { _sceneRenderTarget?.Dispose(); } catch { }
            try { _fullResolutionPingA?.Dispose(); } catch { }
            try { _fullResolutionPingB?.Dispose(); } catch { }
            try { _halfResolutionScratchA?.Dispose(); } catch { }
            try { _halfResolutionScratchB?.Dispose(); } catch { }
            try { _cloudMaskKeep?.Dispose(); } catch { }
            _sceneRenderTarget = _fullResolutionPingA = _fullResolutionPingB = null;
            _halfResolutionScratchA = _halfResolutionScratchB = _cloudMaskKeep = null;
            ReleaseSoftEffectTargets();
            ReleaseWindowGlass();
            // EnsureTargets keys off the scene target being the right size; a null one rebuilds
            // the set, and the cloud mask must not be read as a sky it no longer holds.
            _cloudMaskTick = int.MinValue;
        }

        /// <summary>The chain's own working targets: two full-res ping-pong buffers, the scene
        /// capture, and three half-res scratches. Tracked because the first VRAM sweep missed
        /// them entirely - the tally was applied by a script that looked for "new RenderTarget2D",
        /// and this one is target-typed - so the 130.7 MB first measured was itself an
        /// understatement by about a fifth.</summary>
        /// <summary>Which world sprite won the depth test at each pixel of the relief buffer,
        /// as the sixteen bit rank the recorder handed the replay, high byte in red and low in
        /// green, with the sprite's coverage in alpha. Alpha is the only thing that says a
        /// sprite is there: the clear cannot give two bound targets different colours, so a
        /// pixel with no sprite carries the flat normal's bytes and a meaningless rank.
        /// <para>Written by the relief replay as its second output, so it costs that pass one
        /// more write and no draws of its own. It exists because a render target's DEPTH cannot
        /// be sampled on this build: it is a renderbuffer with no texture behind it.</para></summary>
        private RenderTarget2D? _spriteRankRenderTarget;
        private bool _spriteRankReady;

        /// <summary>radiance_spriterank: whether the relief replay writes the rank buffer at all.
        /// <para>OFF, because nothing reads it. The one thing that did - a lamp refusing to light
        /// what ranks in front of it - was built, measured and taken out again: draw order says
        /// what is drawn later, not what stands between the viewer and the lamp, and in a top-down
        /// room that meant a wall lamp lit nothing below itself. The buffer itself was never the
        /// thing that was wrong (proven at +0.932 against screen row, no measurable cost), so it
        /// stays here switched off rather than being deleted and rediscovered.</para>
        /// <para>Turn it on and dump a frame to see it: the dump carries it as sprite_rank.</para></summary>
        internal static bool SpriteRankWanted;

        /// <summary>The rank buffer, or null when this frame did not draw one.</summary>
        internal RenderTarget2D? SpriteRankBuffer => _spriteRankReady ? _spriteRankRenderTarget : null;

        private RenderTarget2D CreateRenderTarget(int width, int height, SurfaceFormat format) =>
            VramTally.Track(new RenderTarget2D(_device, width, height, false, format, DepthFormat.None, 0,
                RenderTargetUsage.PreserveContents), "effect chain buffers");

        /// <summary>The stages that will run this frame, in their fixed order.
        ///
        /// <para>This is where a stage EARNS its place: each one is gated on its setting, on
        /// what the scene actually contains, and on a presence fade that is still above zero,
        /// so a stage that has just been switched off keeps rendering until it has faded out.
        /// Splitting it out of Apply is what makes that readable: Apply is now the shape of a
        /// frame, and the question "why is this effect not running" has one place to look.</para>
        ///
        /// <para>Returns the pipeline's own reused list, not a new one - a fresh list per frame
        /// is 60 allocations a second for no reason. Nothing outside a frame may hold on to it.</para>
        /// </summary>
        private List<Action<SpriteBatch, Texture2D, RenderTarget2D, ModConfig>> BuildStageList(
            ModConfig config)
        {
            // Build the active stage list (fixed order), then run them ping-pong so
            // the last stage writes straight back into the game's target.
            bool outdoors = Game1.currentLocation?.IsOutdoors ?? false;

            // PRESENCE fades: any stage that (re)appears mid-play — a warp, water coming
            // on screen, stepping outdoors, a cutscene ending — eases in over ~0.5 s
            // instead of popping. A stage that is OFF this frame resets to 0 so its next
            // appearance fades again. (God rays and fog have their own eases already.)
            // A WARP is the one place a hard reset is right: the new map's frame has nothing
            // in common with the old one, and the game's own fade-to-black covers it.
            // ARRIVING SOMEWHERE IS NOT A CHANGE IN THE LIGHT. The amounts below whose target
            // can be worked out on the spot - the shafts, the fog, the mist - are SET to it on the
            // frame the room changes rather than eased up from nothing. Walking out of the
            // farmhouse into a bright morning, the beams used to arrive over half a second, which
            // reads as the light being switched on rather than as light that was already there;
            // the game's own fade-to-black covers the step. The same reasoning the exposure meter
            // already follows, for the same complaint. The fades that wait on a mask being built
            // (water, cloud, lighting, the building shadow) keep easing in: their target is not
            // knowable until the thing exists, and snapping them would show a stage before its
            // buffer is ready.
            bool arrivedThisFrame = !ReferenceEquals(Game1.currentLocation, _fadeLocation);
            if (arrivedThisFrame)
            {
                _fadeLocation = Game1.currentLocation;
                _fadeWater = _fadeCloud = _fadeLighting = _fadeFlood = _fadeTilt = _fadeBuildingShadow = 0f;
                // And the one frame where a stall costs nothing: the game's own fade-to-black is
                // over the picture. Work that would otherwise land mid-stride, the first time each
                // thing scrolled into view, is done here instead.
                PrewarmArtBaseSpans(Game1.currentLocation);
                SheetUpscaler.Cache.AllowBurstThisTick();
                SheetUpscaler.SoftSprites.AllowBurstThisTick();
                // Snapped rather than eased, because a door is the only way in or out of a room:
                // easing it across the warp would ramp the outdoor amount of blur in over the
                // same half second the tilt itself is fading in, then pull it back down again.
                _tiltIndoorEase = outdoors ? 0f : 1f;
            }

            // Reused list + cached delegates: method-group conversion allocates a new
            // delegate per call, which at 60fps × up to 9 stages is constant GC churn.
            var stages = _stages;
            stages.Clear();
            _stageNameIndices.Clear();
            _lightingStageDelegate ??= RenderLighting; _waterStageDelegate ??= RenderWater; _cloudShadowStageDelegate ??= RenderCloudShadow;
            _buildingShadowStageDelegate ??= RenderBuildingShadow;
            _bloomStageDelegate ??= RenderBloom; _fogStageDelegate ??= RenderFog;
            _colorGradeStageDelegate ??= ColorGrade; _tiltShiftStageDelegate ??= RenderTiltShift; _finishingStageDelegate ??= RenderFinishing;
            _floodStageDelegate ??= RenderFloodLight;
            // Lighting first, so everything downstream (bloom/god rays/grade) sees the
            // lit result. FLOOD lighting (occlusion-aware GI lightmap) supersedes the
            // old screen-space lighting stage when enabled — they model the same thing.
            // The two lighting models are mutually exclusive, so a config switch is a
            // CROSS-fade: the outgoing one keeps rendering (and keeps its inputs built)
            // until its presence reaches zero, or the room would flash unlit for ~0.5 s.
            // Which model computes the GI lightmap. The cascades are wanted by the setting, refused
            // by a device without RGBA16F targets, and the switch between the two is a cross-fade
            // in the shader (LightMapBlend): both maps are built while the blend is in between,
            // and only the one that shows once it has settled. The cascades need the occluder
            // window, so they run after it.
            bool cascadesWanted = config.FloodGiModel == GiModel.Cascades && _cascadesEffect != null && !_cascades.Refused;
            _lastCascadesInUse = cascadesWanted;
            Approach(ref _cascadeBlend, cascadesWanted ? 1f : 0f, 0.08f);
            bool floodMapWanted = _cascadeBlend < 0.999f;
            bool floodOn = config.FloodLightingEnabled && _floodEffect != null
                && (!floodMapWanted || TimedBuild(config, 0, () => _flood.Build(_device, config)));
            bool classicOn = !floodOn && config.LightingEnabled && _lighting != null;
            if (floodOn)
            {
                long lightListStart = ChainStepBegin();
                BuildLightList(config);       // direct-light pools (shader term)
                ChainStepEnd(ChainStep.LightList, lightListStart);
                _isFloodOcclusionReady = TimedBuild(config, 1, () => BuildFloodOccluders(config));
                _cascadesReady = _cascadeBlend > FadeGone && _isFloodOcclusionReady
                    && TimedBuild(config, 0, () => BuildCascades(config));
                // Nothing to show yet (first frame, or the device refused): the flood carries the
                // frame alone. Not a pop, because the cascades' map was never on screen.
                if (!_cascadesReady)
                    _cascadeBlend = 0f;
            }
            else if (classicOn)
            {
                long lightListStart = ChainStepBegin();
                classicOn = BuildLightList(config);
                ChainStepEnd(ChainStep.LightList, lightListStart);
            }
            if (classicOn)
                _shadowsReady = config.LightingShadows && TimedBuild(config, 2, () => BuildOccluderMask());
            _fadeFlood = floodOn ? Ease01(_fadeFlood) : Ease0(_fadeFlood);
            _fadeLighting = classicOn ? Ease01(_fadeLighting) : Ease0(_fadeLighting);
            if (_fadeFlood > FadeGone) AddStage(_floodStageDelegate!, 0);
            if (_fadeLighting > FadeGone) AddStage(_lightingStageDelegate!, 1);
            // Water ripple first (only if the current location actually has visible
            // water tiles), so everything downstream sees the refracted result.
            // Reflection is independent of the shimmer toggle: either switch keeps
            // the stage alive (the other's params are zeroed inside RenderWater).
            bool waterAllowedHere = WaterAllowedIn(Game1.currentLocation, config);
            // The mask is still rebuilt every frame it needs to be; what changed is that its
            // window-local answer no longer decides whether the STAGE exists. That answer flips
            // every few tiles as the player walks, and each flip is a chance for the presence
            // fade to be wrong - which it was, twice, both times reading as a flash near water.
            // The location's answer changes only on a warp, behind the game's own fade.
            // With every water switch off, skip the build entirely: gather+compose ran on each
            // tile crossing for a result nothing rendered (reported as stutter near water with
            // water disabled). Gated on the GLOBAL flags and the fade only - never the
            // window-local answer above - and kept alive through the fade-out so a toggle
            // still decays instead of popping.
            bool waterConfigOn = config.WaterEnabled || config.WaterReflection;
            if ((waterConfigOn && waterAllowedHere) || _fadeWater > FadeGone)
                TimedBuild(config, 3, () => BuildWaterMask());
            bool waterOn = waterConfigOn && _water != null && waterAllowedHere
                && Game1.currentLocation is { } waterLocation && LocationHasWater(waterLocation);
            _fadeWater = waterOn ? Ease01(_fadeWater) : Ease0(_fadeWater);
            // Still rendered while fading: the mask is world-anchored, so the last one built
            // stays correct for the decay frames. Switching the water effect off (or opting a
            // room out from the tuner) used to drop the whole surface in one frame.
            // With ZERO water pixels in the mask window the whole pass is a pixel-identical
            // copy (every shader term is mask-gated), so skip the full-screen draw. This is
            // NOT the twice-reverted flash-near-water mistake: the presence fade above stays
            // driven by the LOCATION answer, so when water scrolls back into the window the
            // stage rejoins at full fade and the surface simply enters at the screen edge -
            // no ramp, no flash. Verified pixel-identical on the perfbase tour dumps.
            // SKIPPING THE PASS IS A VISIBLE CHANGE, so it has to fade like everything else.
            // Dropping it the moment the mask window holds no water was measured as
            // pixel-identical at the tour's frozen spots and shipped on that basis - but a
            // frozen spot is never standing ON the boundary. Walking across it in Town, the
            // whole frame changed by about 4% in the frame the pass joined or left (Town
            // x=29 walking south, y=86 to y=88; and y=90 walking east, x=35 to x=37), which
            // is the "lighting spontaneously gets dimmer and brighter" report. With the pass
            // forced off the same step measures 0.3%, so it belongs entirely to this gate.
            // The presence blend below already exists to fade this pass; the skip simply
            // jumped over it. Now the gate eases, and the pass is only dropped once the ease
            // has reached zero - by which point there is nothing left to drop.
            _waterInMaskEase = _hasWaterInMask ? Ease01(_waterInMaskEase) : Ease0(_waterInMaskEase);
            long waterWatchStart = ChainStepBegin();
            ReportWaterWatch();
            ChainStepEnd(ChainStep.WaterWatch, waterWatchStart);
            bool waterStageRuns = _fadeWater > FadeGone && _water != null && _waterMask != null && _waterInMaskEase > FadeGone;
            // Map mist the world draw already skipped is owed to this frame even when the water
            // stage has just stopped wanting to run, so the stage stays for this one frame, at a
            // presence that is a plain copy once its fades are gone (see MistLayers).
            bool waterStageCarriesMist = !waterStageRuns && _water != null && _waterMask != null && MistLayers.WaitingOnThisScreen;
            if (waterStageRuns || waterStageCarriesMist) AddStage(_waterStageDelegate!, 2);
            _emissiveAfterWater = waterStageRuns || waterStageCarriesMist;
            // Rain in the AIR must not ripple with the water under it: while the water stage
            // runs, it carries the sky half of the precipitation on its own output instead.
            // Mist on a map's always-front layer is air too, and goes the same way.
            PrecipitationSystem.DeferSkyDrawing(waterStageRuns);
            MistLayers.HoldOnThisScreen(waterStageRuns);
            // Wet world: after water so the puddled ground sits on the frame the ripple just
            // left, before cloud shadows so overcast shade lands on already-wet ground, and
            // early enough that bloom and the grade both see the wet look. The wetness scalar
            // is the slow world truth; this fade is the half-second screen-side ease that
            // covers toggles and doorways.
            bool wetOn = config.WetWorldEnabled && _wetEffect != null && outdoors
                && (WetnessNow > 0.004f || LocalSky.RainLandsHere || DryLampLightWanted(config));
            _fadeWet = wetOn ? Ease01(_fadeWet) : Ease0(_fadeWet);
            _wetPuddleMirrorWanted = wetOn && !DynamicReflectionsPresent && !WetPuddlesMirrorTheScene
                && config.WetWorldPuddles > 0.01f && PuddleAmountNow > 0.05f;
            _wetWantsSpriteMask = wetOn;
            if (_fadeWet > FadeGone && _wetEffect != null) AddStage(_wetStageDelegate ??= RenderWetWorld, 11);
            // Snow on the tops of placed things, after the wet ground (which stands down under snow)
            // and before the cloud shadows, bloom and grade, which all lie over it as over the snow
            // the game paints itself.
            bool snowCapsOn = config.SnowCapsEnabled && _snowCapsEffect != null && SnowLiesHere(Game1.currentLocation);
            _fadeSnowCaps = snowCapsOn ? Ease01(_fadeSnowCaps) : Ease0(_fadeSnowCaps);
            _snowCapsWantSpriteMask = _fadeSnowCaps > FadeGone;
            if (_fadeSnowCaps > FadeGone && _snowCapsEffect != null && SpriteMaskReady && _spriteMaskRenderTarget != null)
                AddStage(_snowCapsStageDelegate ??= RenderSnowCaps, 12);
            // Cloud shadows drift over the ground — outdoors only, and first so later
            // effects (bloom/grade) see the shadowed scene. They are SUNLIGHT (or moonlight)
            // being blocked, so they fade with dusk and at night exist only under a bright
            // moon — never stamped over lamp-lit ground on a dark night.
            // Rain, storm and snow put a solid overcast between the sun and the ground: no
            // direct beam is left for a cloud to punch a crisp gap in, so the sharp drifting
            // banks of a clear day must not roll across a rainy one. Cutting them entirely
            // read as the effect being broken though (reported as "cloud shadows do not
            // appear"), and a real overcast is not uniform either — it is slow, heavy mass
            // with soft variation. So keep a fraction of the strength and reshape the field:
            // fewer, larger, slower banks covering most of the ground (see RenderCloudShadow,
            // which reads _cloudOvercastBlend). God rays and the night mist still bow out of
            // this weather completely; they are direct-beam effects with nothing to soften to.
            //
            // Eased rather than switched: weather mods (Cloudy Skies) can flip this mid-day, and
            // the presence fade only ramps a stage back IN, so a hard cut here would pop.
            bool cloudOvercast = LocalSky.IsClouded;
            Approach(ref _cloudWeatherAmount, cloudOvercast ? 0f : 1f, 0.05f);   // ~1s
            _cloudOvercastBlend = 1f - _cloudWeatherAmount;
            // Tomorrow's weather is already settled and already public: the television forecast
            // reads it out over breakfast. A sky that gives no sign of it is the one thing on
            // screen that does not know. So on the afternoon before rain the cover thickens and
            // the light loses a little of its warmth, arriving across the whole of the afternoon
            // rather than at an hour, and it is worth nothing on a day that stays clear.
            Approach(ref _stormWarningEased, StormWarningTarget(config), 0.05f);
            _cloudDayFactor = CloudDayFactor() * MathHelper.Lerp(OvercastCloudStrength, 1f, _cloudWeatherAmount);
            // On the Summit the picture is mostly sky, and a cloud's shadow drifted across the sky itself (lexie0905).
            bool cloudOn = config.CloudShadowEnabled && _cloudShadow != null && outdoors && _cloudDayFactor > 0.02f
                && Game1.currentLocation is not StardewValley.Locations.Summit;
            _fadeCloud = cloudOn ? Ease01(_fadeCloud) : Ease0(_fadeCloud);
            if (_fadeCloud > FadeGone && _cloudShadow != null) AddStage(_cloudShadowStageDelegate!, 3);
            // A building's shadow rides here rather than in the sort, and it borrows the cloud
            // shadow's shader to do it (see RenderBuildingShadow). Eased like every other stage:
            // walking indoors, the sun going in, or the switch being turned off all have to ramp
            // it out rather than drop it in one frame.
            bool buildingShadowOn = config.DirectionalShadowsEnabled && config.DirectionalShadowObjects
                                    && config.DirectionalShadowBuildings && outdoors
                                    && ShadowRenderer.BuildingSunShadowReady;
            _fadeBuildingShadow = buildingShadowOn ? Ease01(_fadeBuildingShadow) : Ease0(_fadeBuildingShadow);
            if (_fadeBuildingShadow > FadeGone && _cloudShadow != null) AddStage(_buildingShadowStageDelegate!, 4);
            // Lamp shafts are drawn INSIDE the flood pass now, from the same occluder mask the sun
            // shafts march (floodlight.fx, LampShaftStrength); the bright-pass stage that used to
            // sit here is gone with its shader. What is decided here is only their presence, eased
            // so weather and daylight fade them rather than flip them.
            {
                // Rain/snow: the overcast sky kills visible shafts outdoors, and under a glass
                // roof, which is the same sky.
                bool underSky = outdoors
                    || (config.GodRaysSunGlassRoof && ShadowRenderer.UnderAGlassRoof(Game1.currentLocation));
                bool overcast = underSky && LocalSky.IsClouded;
                // Shafts are a LOW-LIGHT phenomenon: they exist where a bright source beats a
                // dim surround. At high noon outdoors nothing on screen is dim, so ride the
                // presence down to 30% at midday and back to full by 08:00 / 17:00. Indoors
                // untouched: a lamp in a dark room is exactly what shafts are for.
                float rayDay = 1f;
                if (underSky)
                {
                    int minutesNow = (Game1.timeOfDay / 100) * 60 + Game1.timeOfDay % 100;
                    rayDay = 1f - 0.7f * (1f - MathHelper.Clamp(Math.Abs(minutesNow - 750) / 270f, 0f, 1f));
                }
                float rayTarget = (config.GodRaysEnabled && config.FloodLightingEnabled && !overcast) ? rayDay : 0f;
                if (arrivedThisFrame) _godRayAmount = rayTarget;
                else Approach(ref _godRayAmount, rayTarget, 0.05f); // ~0.5s fade
            }
            // At an intensity of zero the composite returns the scene untouched, so the four
            // passes were fill for nothing; the stage is left out until there is something to add.
            if (config.BloomEnabled && _bloom != null && config.BloomIntensity > 0f) AddStage(_bloomStageDelegate!, 5);
            // Fog is a weak, patchy effect indoors (and covers the black border), so outdoors only.
            // DAY fog and NIGHT mist are separate effects with separate toggles: day fog
            // fades out over dusk exactly as the night mist (sparse blue wisps, clear
            // weather only) fades in. Both amounts are EASED so toggling never pops.
            float night = NightFactorNow();
            float dayTarget = (config.FogEnabled && outdoors) ? config.FogDensity * (1f - night) * MorningFogLeft(config) : 0f;
            // A mine level whose air is thick is the one INDOOR place with real fog in it, and the
            // game draws it as one tile stamped across the screen. Ours goes over the top of it,
            // which does two things the tiling cannot: it moves, and it takes the glow of the
            // torches out of the lightmap, so a lamp in the fog reads as a lamp in fog. The mine's
            // own fog is left alone underneath; this adds, it does not replace.
            // Two different thicknesses of air down there: the timed fog of an infested level
            // (isFogUp, which the game raises and clears on its own clock) and the standing haze
            // of the mushroom levels (ambientFog). Either counts.
            bool mineAirIsThick = Game1.currentLocation is StardewValley.Locations.MineShaft mineHere
                                  && (mineHere.isFogUp.Value || mineHere.ambientFog);
            MineAirIsThick = mineAirIsThick;
            float mistTarget = (config.FogNightMist && outdoors && !LocalSky.IsRaining && !LocalSky.IsSnowing)
                ? config.FogNightMistDensity * night
                : (mineAirIsThick ? config.MineFogMist : 0f);
            if (arrivedThisFrame) { _fogDayAmount = dayTarget; _fogMistAmount = mistTarget; }
            else
            {
                Approach(ref _fogDayAmount, dayTarget, 0.035f);    // ~0.5-1s ease
                Approach(ref _fogMistAmount, mistTarget, 0.035f);
            }
            if (Math.Abs(dayTarget - _fogDayAmount) < 0.003f) _fogDayAmount = dayTarget;
            if (Math.Abs(mistTarget - _fogMistAmount) < 0.003f) _fogMistAmount = mistTarget;
            if ((_fogDayAmount > 0.004f || _fogMistAmount > 0.004f) && _fogEffect != null
                && (outdoors || mineAirIsThick)) AddStage(_fogStageDelegate!, 6);
            // Grade / finishing eases live HERE (not in the stage bodies) so the fused
            // tail path and the fallback path advance them exactly once per frame each.
            bool eventNow = Game1.eventUp || Game1.CurrentEvent != null;
            Approach(ref _toneMapEase, config.ColorGradeEnabled && config.ColorGradeToneMap ? 1f : 0f, 0.08f);
            Approach(ref _vignetteEase, config.VignetteEnabled ? 1f : 0f, 0.08f);
            Approach(ref _caEase, config.ChromaticAberrationEnabled && !eventNow ? 1f : 0f, 0.15f);
            Approach(ref _seasonDriftEase, config.SeasonDrift && SeasonDriftHere() ? 1f : 0f, 0.05f);
            // The haze's sources come from the same scan the water-breath particles use; the
            // scan is called here too so the haze works with the particle switch off. It
            // early-outs unless the camera crossed a tile.
            long breathScanStart = ChainStepBegin();
            ScanWaterBreathSources(config);
            ChainStepEnd(ChainStep.BreathScan, breathScanStart);
            Approach(ref _heatHazeEase, config.HeatHazeEnabled && HeatOnScreen ? 1f : 0f, 0.05f);
            bool hazeLive = _heatHazeEase > FadeGone && _heatMapTexture != null;
            bool gradeWanted = (config.ColorGradeEnabled || config.BlueLightFilter > 0.001f || SeasonDriftNow(config) > 0f) && _colorGrade != null;
            bool finishWanted = (config.VignetteEnabled || config.ChromaticAberrationEnabled || hazeLive) && _finishing != null;
            // Tilt-shift presence first (its fade must be updated before the tail decision):
            // NOT during events - the game draws the event UI (SKIP button) as part of the
            // world frame, and the bottom blur band smears it unreadable. Cutscenes keep
            // the rest of the stack (grade/bloom/fog/clouds) for the cinematic look.
            // And not at a strength of zero, where the composite returns the sharp frame and the
            // two blur passes are fill for nothing; the fade below eases it out as it always did.
            bool tiltOn = config.TiltShiftEnabled && _tiltShift != null && !eventNow && config.TiltShiftStrength > 0f;
            _fadeTilt = tiltOn ? Ease01(_fadeTilt) : Ease0(_fadeTilt);
            // Kept moving even while the blur is off, so it is already where it belongs on the
            // frame the blur comes back. A location that turns its own roof on and off without a
            // warp is the case this ramp exists for; a door snaps it above instead.
            Approach(ref _tiltIndoorEase, outdoors ? 0f : 1f, 0.08f);
            bool tiltLive = _fadeTilt > FadeGone && _tiltShift != null;
            // Fused tail: ONE draw instead of grade + finishing whenever both are wanted,
            // CA is dormant, and tilt-shift is not in the chain. With CA live the fused
            // pass cannot match the separate passes exactly (it needs neighbour samples of
            // the graded image); with tilt live the order grade -> tilt -> finishing has a
            // stage in the middle, so fusing the ends would change what gets blurred. Both
            // fall back to the old chain; at the CA swap boundary its contribution is
            // below the FadeGone floor, well under a pixel of channel split.
            // The fused tail does not know the haze, so a screen with live heat on it takes
            // the separate grade + finishing path. Heat on screen means a volcano floor or a
            // hot spring, which is exactly where one extra pass is worth the shimmer.
            bool useTail = _tail != null && gradeWanted && finishWanted && _caEase <= FadeGone && !tiltLive && !hazeLive;
            if (!useTail && gradeWanted)
                AddStage(_colorGradeStageDelegate!, 7);
            // Kept in the list while it decays, so a cutscene STARTING pulls the blur out
            // smoothly instead of snapping the frame sharp (it already eased back in).
            if (tiltLive) AddStage(_tiltShiftStageDelegate!, 8);
            // Finishing (vignette + chromatic aberration): true camera-lens pass, last.
            // (CA is zeroed inside during events — it fringes the SKIP button's text.)
            if (useTail)
                AddStage(_tailStageDelegate ??= RenderTail, 10);
            else if (finishWanted)
                AddStage(_finishingStageDelegate!, 9);
            return stages;
        }

        public void Apply(SpriteBatch spriteBatch, ModConfig config)
        {
            // Before anything reads a fade. Stamped here rather than per ease so that all thirty
            // of them step by the same amount, and stamped even on the early return below: a
            // frame the chain sat out is still a frame that passed, and the fade that resumes
            // afterwards should not be handed the whole gap at once.
            StampEaseClock();
            // One slice of this frame for the whole-map walks, shared between all three of them.
            _mapScanBudget.BeginFrame();
            // The window detail's boxes are found once per frame by whichever stage asks first.
            _windowZonesBuilt = false;
            if (!AnyEffectActive(config))
            {
                _masterFade = 0f; // reset so the stack fades back in next time it's enabled
                // A capture asked for while the whole stack is switched off is the honest vanilla
                // half of a before/after pair: the chain never ran, and the draw-time shadows are
                // off with it. This is the only return path in that state, so the capture has to
                // be taken here or it never happens at all.
                if (_pendingDump != null) WriteDisabledDump(spriteBatch, config);
                return;
            }

            _timingOn = config.DebugLogging;
            _chainCostStarted = FrameCost.Begin(FrameCost.Part.Chain);
            _chainCostGridsAtStart = FrameCost.RunningGrids();
            _chainCostParticlesAtStart = FrameCost.Running(FrameCost.Part.Particles);
            if (config.DebugLogging) { _frameCount++; _performanceStopwatch.Restart(); }

            if (CurrentlyBoundTarget() is not RenderTarget2D target)
            {
                if (config.DebugLogging) { _skippedNoTargetCount++; MaybeLogDiag(); }
                return;
            }

            int width = target.Width, height = target.Height;
            ChooseRenderSize(config, target, width, height, out int scaledWidth, out int scaledHeight,
                             out bool scaled, out float renderScale);

            // Tracked whatever the logging setting says. radiance_bench prints this size to any
            // player who runs it, and with the tracking behind DebugLogging it printed -1x-1 to
            // everyone who had not turned debug logging on, which is a diagnostic reporting that
            // it does not know where it is.
            if (width != _lastViewportWidth || height != _lastViewportHeight)
            {
                if (_lastViewportWidth != -1)
                    _renderTargetResizeCount++;
                _lastViewportWidth = width;
                _lastViewportHeight = height;
            }

            if (config.DebugLogging)
            {
                _appliedFrameCount++;
                if (!_loggedOnce) { _monitor.Log($"Post-process {width}x{height}, format={target.Format}.", LogLevel.Debug); _loggedOnce = true; }
                MaybeLogDiag();
            }

            // Flush SMAPI's pending world draws into `target`.
            spriteBatch.End();

            // Declared out here so the recovery path below can tell whether the scene buffer holds
            // THIS frame. Redrawing a capture that was never taken would put an old frame on
            // screen, which is worse than the half-processed one it was meant to rescue.
            bool captureTaken = false;

            try
            {
                // The CAPTURE is decided further down, once the stage list is known: at full
                // resolution it is a byte-for-byte copy of a frame the chain could simply have
                // read where it lay, and it measured as a third of the chain's own GPU time
                // together with the upscale. See the comment at the capture itself.

                // The wetness clock ticks with the frame whether or not the wet pass runs,
                // so the ground is already wet when the player switches the feature on mid-storm.
                // Each step is timed on its own (RenderPipeline.ChainSteps.cs): the chain's one
                // cost row hid where a split screen was spending ten times a single one.
                long stepStart = ChainStepBegin();
                AdvanceWetness();

                var stages = BuildStageList(config);
                ChainStepEnd(ChainStep.StageList, stepStart);
                // The sprite normal buffer for this frame, before the chain copies the scene: it is
                // read by the flood stage and must be bound to nothing by then.
                stepStart = ChainStepBegin();
                RenderNormalPass(config, target);
                ChainStepEnd(ChainStep.NormalPass, stepStart);

                // Into the game's own frame, before the chain copies it: particles drawn here are
                // lit, rippled, bloomed and graded exactly like the map pixels around them. The
                // stage list has to exist first because it says which lighting stage will carry
                // the emissive half.
                stepStart = ChainStepBegin();
                UpdateAndDrawAmbientParticles(spriteBatch, config, width);
                ChainStepEnd(ChainStep.Particles, stepStart);

                stepStart = ChainStepBegin();
                Texture2D chainSource = CaptureSceneForChain(spriteBatch, target, stages, scaledWidth, scaledHeight, scaled, ref captureTaken);
                ChainStepEnd(ChainStep.Capture, stepStart);

                // Auto-exposure meters the scene the chain is about to work on and eases the
                // exposure. It reads whichever image that is, rather than the capture buffer by
                // name, or a skipped capture would leave it metering a frozen frame forever.
                stepStart = ChainStepBegin();
                if (config.ColorGradeEnabled && config.ColorGradeAuto)
                    UpdateAutoExposure(spriteBatch, chainSource);
                else
                    // AND BACK TO NEUTRAL WHEN THE METER IS SWITCHED OFF. The meter is the only
                    // writer of this number, so turning auto off used to leave whatever it was
                    // reading at that moment multiplying the whole picture for the rest of the
                    // session: stand somewhere bright, switch auto off, and the screen stays dim
                    // with no setting that explains it. It eases rather than snapping, because a
                    // whole-frame gain that jumps is the pop this family exists to avoid, and it
                    // eases every frame rather than every fourth, so the picture the player just
                    // asked for arrives within about a fifth of a second.
                    Approach(ref _meteredExposure, 1f, MeteredExposureEaseRate);
                ChainStepEnd(ChainStep.Exposure, stepStart);

                RunBenchExtraChains(spriteBatch, chainSource, stages, config);

                stepStart = ChainStepBegin();
                Texture2D current = RunStageChain(spriteBatch, chainSource, target, stages, scaled, config);
                ChainStepEnd(ChainStep.Passes, stepStart);
                stepStart = ChainStepBegin();
                current = UpscaleToWindow(spriteBatch, current, target, stages.Count, scaled, config, width, height, renderScale);
                FillGainProbe(spriteBatch, target, stages.Count);
                ChainStepEnd(ChainStep.Upscale, stepStart);
                stepStart = ChainStepBegin();
                FinishFrame(spriteBatch, target, stages.Count, width, height, config);
                // The lightning afterglow rides over the finished frame: a ~200 ms warm lift
                // after the game's white flash ends, the retina holding the image.
                LightningEffects.DrawAfterglow(spriteBatch, width, height);
                // Drops on the glass and frost in the corners, over the finished frame and
                // under the UI - so a menu is never rained on and the world always is.
                ScreenEdgeDrops.Draw(spriteBatch, config, width, height, current);
                // After every stage has had its say, so the columns are the values the frame was
                // actually built from rather than the ones it started with.
                ReportBrightWatch(config);
                ReportMark(config);
                KeepTunerBackdrop(spriteBatch, target);
                ChainStepEnd(ChainStep.Finish, stepStart);
            }
            catch (Exception exception)
            {
                RecoverFromChainFailure(spriteBatch, target, exception, captureTaken, width, height);
            }
            finally
            {
                // Whatever happened above, the game's own target must be bound before we
                // hand the (reopened) batch back to SMAPI.
                try
                {
                    if (!ReferenceEquals(CurrentlyBoundTarget(), target))
                        _device.SetRenderTarget(target);
                }
                catch (Exception exception) { QuietFailures.Note("effect chain: binding the game's target back", exception); }
            }

            try
            {
                spriteBatch.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, SamplerState.PointClamp);
            }
            catch (InvalidOperationException)
            {
                // Batch already open (an exotic failure path left it running) — that's the
                // state SMAPI expects anyway, so continue.
            }

            // The benchmark's amplified frames run the chain seven times on purpose: charging
            // that to the meter would report a cost nobody pays while playing.
            if (_benchExtraChains == 0 && BenchExtraShadowRuns == 0)
                FrameCost.End(FrameCost.Part.Chain, _chainCostStarted,
                    FrameCost.RunningGrids() - _chainCostGridsAtStart
                    + FrameCost.Running(FrameCost.Part.Particles) - _chainCostParticlesAtStart);
            if (config.DebugLogging)
            {
                _performanceStopwatch.Stop();
                double milliseconds = _performanceStopwatch.Elapsed.TotalMilliseconds;
                _performanceTotalMilliseconds += milliseconds;
                if (milliseconds > _performanceMaxMilliseconds) _performanceMaxMilliseconds = milliseconds;
            }
        }

        /// <summary>
        /// The chain threw. Say why in a way a reporter's log can be read from, then put the
        /// captured frame back on screen so the player sees the game rather than half of ours.
        /// </summary>
        private void RecoverFromChainFailure(SpriteBatch spriteBatch, RenderTarget2D target,
                                             Exception exception, bool captureTaken, int width, int height)
        {
                _monitor.Log($"Post-process failed, leaving frame unmodified this frame: {exception.Message}", LogLevel.Warn);
                // The message ALONE is useless. "Index was out of range" repeated forty times named
                // neither the list nor the pass, and finding it meant reading the light code by eye
                // looking for a plausible index - which is exactly the guessing this mod's
                // diagnostics exist to replace. Once per session, on the first failure, the whole
                // exception goes in at Error so the SMAPI log a reporter attaches already carries
                // the line number. Once, because a per-frame fault would otherwise write a stack
                // trace sixty times a second into their log file.
                if (!_loggedPostProcessFailure)
                {
                    _loggedPostProcessFailure = true;
                    _monitor.Log("First failure in full (this is logged once per session):\n" + exception, LogLevel.Error);
                }
                // A stage may have thrown between a Begin and its End — close the batch
                // first, or the recovery Begin below throws too (and would escape).
                try { spriteBatch.End(); } catch { }
                try
                {
                    _device.SetRenderTarget(target);
                    spriteBatch.Begin(SpriteSortMode.Deferred, BlendState.Opaque, SamplerState.PointClamp);
                    if (captureTaken && _sceneRenderTarget != null) spriteBatch.Draw(_sceneRenderTarget, new Rectangle(0, 0, width, height), Color.White);
                    spriteBatch.End();
                }
                catch { /* give up this frame */ }
        }

        /// <summary>
        /// How big the chain's own buffers are for this frame, and the targets to match.
        /// <para>The game's frame stays full size; only our passes work smaller, which is a
        /// quadratic saving on the fill rate that actually bounds this mod.</para>
        /// </summary>
        private void ChooseRenderSize(ModConfig config, RenderTarget2D target, int width, int height,
                                      out int scaledWidth, out int scaledHeight, out bool scaled, out float renderScale)
        {
            _lastConfig = config;
                // RENDER SCALE: the game's own frame stays full size; only our chain works on a
                // smaller image, which is a quadratic saving on the fill rate that actually bounds
                // this mod. Every builder is anchored to Game1.viewport (tiles/world px) rather
                // than the render target, and every shader input is UV or tile space, so nothing
                // downstream has to learn about the smaller buffers - see EnsureTargets.
                // The player's setting is the CEILING; the controller may ask for less when the frame
                // is not keeping up, and gives it back when it is (RenderPipeline.AutoScale.cs).
                renderScale = AutoRenderScale(config, MathHelper.Clamp(config.RenderScale, 0.5f, 1f));
                // A map screenshot is a picture to keep: every chunk at full size, whatever the
                // live view runs at.
                if (MapScreenshotEffects.Active)
                    renderScale = 1f;
                // ZOOMED OUT. The game does not shrink the world when you zoom out - it draws the same
                // world pixels into a BIGGER buffer (window size / zoom) and then scales that whole
                // buffer down onto the window. At 50% zoom on a 1280x720 window that is a 2560x1440
                // frame: four times the pixels, every one of them averaged away on the way to the
                // screen. Our chain was sized from that frame, so zooming out quadrupled the fill rate
                // of every pass for a picture nobody could see any more of.
                //
                // Measured on an RTX 5080 in Town: the chain went 0.17 ms at 100% zoom to 0.45 ms at
                // 50%, and the report showed "frame 2560x1440, effects computed at 2560x1440" behind a
                // 1280x720 window. On a slower machine that multiplier is the whole of the "zooming out
                // killed my frame rate below 15 fps, snowball effect" report.
                //
                // Working at the buffer's ON-SCREEN size costs nothing visible, because the game's own
                // downscale is about to throw the difference away. It only ever lowers the number the
                // player chose, so someone who has already turned the resolution down keeps their
                // setting. A map screenshot is exempt: that frame is written to a file at full size and
                // never goes near the window.
                float zoomOut = Game1.options?.zoomLevel ?? 1f;
                float chosenScale = renderScale;
                // "Costs nothing visible" above was measured on 5/9 and found wrong: the frame is
                // shrunk to the window size for the chain (a linear read), stretched back into the
                // buffer (another), and only then shrunk by the game to the window (a third). As the
                // window shows it, the world kept 66% of its edge contrast on the farm at 75% zoom
                // and 74% at 90%, against 100% at 100%, and six players reported the world soft
                // while the HUD stayed crisp. Writing back with a point read instead made it worse
                // (59% and 69%), so the round trip cannot be repaired, only avoided: the chain now
                // follows the zoom only below ZoomCouplingBelow, where the buffer is close to four
                // times the window and the frame-rate report that started this lives. At the zooms
                // people actually play at the chain runs at the buffer's size and the game's own
                // shrink is the only resample, as it is without this mod.
                if (zoomOut > 0.05f && zoomOut < ZoomCouplingBelow && !Game1.game1.takingMapScreenshot)
                    renderScale = Math.Max(0.25f, Math.Min(renderScale, zoomOut));
                _scaledByZoom = renderScale < chosenScale - 0.001f;
                scaledWidth = Math.Max(1, (int)Math.Round(width * renderScale));
                scaledHeight = Math.Max(1, (int)Math.Round(height * renderScale));
                scaled = scaledWidth != width || scaledHeight != height;
                _lastScaledWidth = scaledWidth; _lastScaledHeight = scaledHeight;
                _frameWidth = width; _frameHeight = height;
                EnsureTargets(scaledWidth, scaledHeight, target.Format);
                // Made ready beside the chain's own targets whenever the lighter road may be taken,
                // so switching to it never allocates in the frame it starts (see LowerRes).
                if (config.LighterSoftEffects != LighterSoftEffects.Never || SoftEffectsForced == true)
                    EnsureSoftEffectTargets(scaledWidth, scaledHeight, target.Format);
        }

        /// <summary>Copy the game's frame into the chain's own buffer, but only for the four reasons that still
        /// earn it. Returns whatever the chain should read - the copy, or the game's target where the
        /// copy was skipped.</summary>
        private Texture2D CaptureSceneForChain(SpriteBatch spriteBatch, RenderTarget2D target, List<Action<SpriteBatch, Texture2D, RenderTarget2D, ModConfig>> stages, int scaledWidth, int scaledHeight, bool scaled, ref bool captureTaken)
        {
            // THE CAPTURE, and the four reasons to still take one.
            //
            // The chain used to open by copying the game's frame into a buffer of its own and
            // reading the copy. At a render scale below 1 that copy is the downscale and earns
            // its place; at 1.0 it is a byte-for-byte duplicate of an image already sitting in
            // memory, which the first pass could have read where it lay. Measured with the
            // per-pass GPU timer, the capture and the upscale together came to 0.125-0.152 ms
            // against 0.23-0.30 ms for every effect in the chain put together: a third of what
            // the chain costs, spent on moving a picture rather than on changing one.
            //
            // Reading the game's target directly is only safe while nothing writes to it before
            // the chain is finished with it, so the capture is still taken when:
            //   - the chain is SCALED (the copy is the downscale, not a copy)
            //   - fewer than two passes will run (a lone pass would read and write one target)
            //   - the master fade is still lifting, which blends the untouched scene back over
            //     the result and so needs the untouched scene to still exist
            //   - a gain probe or a dump is pending; both compare the two ends of the chain
            // Where it is skipped the result is identical by construction: at 1.0 the sampler
            // is Point and the rectangle is the same size, so the copy could only ever have
            // produced the bytes already there.
            // The master fade is stepped after the stages, and it blends this capture back: an
            // event that paints the screen starts it falling on a frame where it still reads 1.
            bool captureNeeded = scaled || stages.Count < 2 || _masterFade < 1f || FarmEventPaintsTheScreen
                                 || GainProbe || _pendingDump != null;
            if (captureNeeded)
            {
                _device.SetRenderTarget(_sceneRenderTarget);
                // Filtering for the scale round trip, decided by measuring real captures rather
                // than by argument (scratch script, three spots): against the full-res frame,
                // linear down+up leaves roughly HALF the visibly-wrong pixels that point does
                // (5-11% vs 11-24% off by more than 16/255). Point keeps edges hard but puts
                // them in the wrong place, because a game pixel is 4 x zoom screen pixels and
                // that is not a whole number at most zoom levels - so the blocks come back
                // uneven, which also shimmers as the camera moves. Linear is slightly soft but
                // lands the edges where they belong and stays still. Unscaled keeps Point so
                // the 1:1 path is exactly the byte-identical one that was verified.
                spriteBatch.Begin(SpriteSortMode.Deferred, BlendState.Opaque,
                    scaled ? SamplerState.LinearClamp : SamplerState.PointClamp);
                spriteBatch.Draw(target, new Rectangle(0, 0, scaledWidth, scaledHeight), Color.White);
                spriteBatch.End();
                captureTaken = true;
            }
            return captureNeeded ? _sceneRenderTarget! : target;
        }

        /// <summary>Run the whole chain a few extra times into scratch and throw the result away. Only the slope
        /// between one chain and many survives the game's own drawing and the probe's own overhead.</summary>
        private void RunBenchExtraChains(SpriteBatch spriteBatch, Texture2D chainSource, List<Action<SpriteBatch, Texture2D, RenderTarget2D, ModConfig>> stages, ModConfig config)
        {
            // Benchmark amplification: run the whole chain a few extra times into scratch
            // and throw the result away. Only the COST is wanted - the slope between one
            // chain and many is what survives after the game's own drawing and the probe's
            // own overhead cancel out. (Stage bodies that ease a value advance faster
            // while this runs; the benchmark lasts seconds and warns that it flickers.)
            for (int repeat = 0; repeat < _benchExtraChains && stages.Count > 0; repeat++)
            {
                Texture2D scratch = chainSource;
                for (int i = 0; i < stages.Count; i++)
                {
                    RenderTarget2D destination = ReferenceEquals(scratch, _fullResolutionPingA) ? _fullResolutionPingB! : _fullResolutionPingA!;
                    stages[i](spriteBatch, scratch, destination, config);
                    scratch = destination;
                }
            }
        }

        /// <summary>The chain itself: every stage in turn, ping-ponging between the two buffers, each one timed.</summary>
        private Texture2D RunStageChain(SpriteBatch spriteBatch, Texture2D chainSource, RenderTarget2D target, List<Action<SpriteBatch, Texture2D, RenderTarget2D, ModConfig>> stages, bool scaled, ModConfig config)
        {
            Texture2D current = chainSource;
            if (_timingOn) _stageCountTotal += stages.Count;
            for (int i = 0; i < stages.Count; i++)
            {
                // Scaled: even the last stage stays in the small buffers, and one plain quad
                // blows the finished frame back up. That extra full-size write is cheaper
                // than letting the last shader pass do the upscale, and it keeps the
                // upscale filter under our control instead of the stage's sampler.
                RenderTarget2D destination = i == stages.Count - 1 && !scaled
                    ? target
                    : (ReferenceEquals(current, _fullResolutionPingA) ? _fullResolutionPingB! : _fullResolutionPingA!);
                // Timed unconditionally now (see RenderPipeline.StageCost.cs): the chain is the
                // mod's largest GPU cost and the per-pass split is what a report has to carry
                // to be worth reading. Two Stopwatch reads per pass against a 16.67 ms budget.
                int stageNameIndex = _stageNameIndices[i];
                BeginStageCost(stageNameIndex);
                try
                {
                    stages[i](spriteBatch, current, destination, config);
                    _stageFailuresInARow[stageNameIndex] = 0;
                }
                catch (Exception exception)
                {
                    PassOverFailedStage(spriteBatch, current, destination, stageNameIndex, exception);
                }
                double milliseconds = EndStageCost();
                if (_timingOn)
                {
                    _stageMilliseconds[stageNameIndex] += milliseconds;
                    if (milliseconds > _stageMaxMilliseconds[stageNameIndex]) _stageMaxMilliseconds[stageNameIndex] = milliseconds;
                    _stageRunFrames[stageNameIndex]++;
                }
                current = destination;
            }
            EndStageCostFrame(stages.Count);
            return current;
        }

        /// <summary>Stretch the small buffer back to the window, with the sharpening folded into the same draw.</summary>
        private Texture2D UpscaleToWindow(SpriteBatch spriteBatch, Texture2D current, RenderTarget2D target, int stageCount, bool scaled, ModConfig config, int width, int height, float renderScale)
        {
            // Upscale back to the window, linear for the reason above, with RCAS
            // sharpening folded into the same draw (see upscale.fx) so the stretch costs
            // no more than it did while giving most of the softness back. Sharpen harder
            // the further the image was scaled down, matching where the measurements put
            // the best value at each step.
            if (scaled && stageCount > 0)
            {
                if (_upscale != null)
                {
                    GetParam(_upscale, "OutputTexel")?.SetValue(new Vector2(1f / width, 1f / height));
                    float autoSharpen = MathHelper.Lerp(0.5f, 0.25f, (renderScale - 0.5f) / 0.5f);
                    GetParam(_upscale, "Sharpness")?.SetValue(autoSharpen * MathHelper.Clamp(config.RenderSharpness, 0f, 2f));
                    _upscale.CurrentTechnique = _upscale.Techniques["Upscale"];
                    DrawFull(spriteBatch, current, target, _upscale);
                }
                else
                {
                    _device.SetRenderTarget(target);
                    spriteBatch.Begin(SpriteSortMode.Deferred, BlendState.Opaque, SamplerState.LinearClamp);
                    spriteBatch.Draw(current, new Rectangle(0, 0, width, height), Color.White);
                    spriteBatch.End();
                }
                current = target;
            }
            return current;
        }

        /// <summary>Both ends of the chain from the same frame, for the author gain probe.</summary>
        private void FillGainProbe(SpriteBatch spriteBatch, RenderTarget2D target, int stageCount)
        {
            // Both ends of the chain, from the same frame, with the device put back where it
            // was. The scene target still holds the captured frame: stages read it but write
            // to the ping buffers, so it is untouched by the time we get here.
            if (GainProbe && stageCount > 0)
            {
                ProbeSceneMean = ProbeMean(spriteBatch, _sceneRenderTarget!, target);
                ProbeOutMean = ProbeMean(spriteBatch, target, target);
                ProbeGates = $"n{stageCount}"
                    + $" occ{(_isFloodOcclusionReady ? 1 : 0)}"
                    + $" shd{(_shadowsReady ? 1 : 0)}"
                    + $" wmask{(_hasWaterInMask ? 1 : 0)}"
                    + $" fW{_fadeWater:F2} fF{_fadeFlood:F2} fL{_fadeLighting:F2}"
                    + $" fC{_fadeCloud:F2} fT{_fadeTilt:F2} lights{_lightCount}"
                    + $" expo{_meteredExposure:F3}";
            }
        }

        /// <summary>Put the device back, ease the whole stack in, redraw the skip button, then take the GPU probe
        /// and any pending dump - which has to be last, so the dump is the finished picture.</summary>
        private void FinishFrame(SpriteBatch spriteBatch, RenderTarget2D target, int stageCount, int width, int height, ModConfig config)
        {
            // Every config-enabled stage can still bail at runtime (indoors, no water,
            // no lights, rays faded out). If none ran, the device is still on _sceneRenderTarget
            // from the capture — restore the game's target or everything drawn after
            // us this frame lands in our scratch buffer.
            if (stageCount == 0)
                _device.SetRenderTarget(target);

            // Ease the whole stack in: blend the untouched scene back over the
            // result and let it fade out, so effects don't pop on when enabled
            // or after a load. `current` is the game's target at this point.
            _masterFade = FarmEventPaintsTheScreen
                ? RampTo0(_masterFade, MasterFadeOutUnderFarmEvent)
                : RampTo1(_masterFade, MasterFadeInPerFrame);
            if (_masterFade < 1f && stageCount > 0)
            {
                _device.SetRenderTarget(target);
                spriteBatch.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, SamplerState.PointClamp);
                spriteBatch.Draw(_sceneRenderTarget, new Rectangle(0, 0, width, height), Color.White * (1f - _masterFade));
                spriteBatch.End();
            }

            RedrawEventSkipButton(spriteBatch, target);

            if (GpuProbe)
            {
                double gpuMilliseconds = ProbeGpuTime(spriteBatch, target);
                if (BenchRunning)
                    BenchTick(config, gpuMilliseconds);
                else if (EffectCostRunning)
                    EffectCostTick(config, gpuMilliseconds);
            }

            // Last thing in the frame, so the capture is the finished picture (skip button
            // included). A failed dump must not cost the player their frame, so it carries
            // its own guard.
            if (_pendingDump != null)
            {
                try { WriteDump(spriteBatch, target, width, height, config); }
                catch (Exception exception) { _monitor.Log($"radiance_dump failed: {exception.Message}", LogLevel.Warn); }
                finally { _pendingDump = null; }
            }
            // The burst rides the same finished frame the dump does. Its own guard, for the same
            // reason: a diagnostic must never cost the player their frame.
            if (_burstFramesWanted > 0)
            {
                try { CaptureBurstFrame(spriteBatch, target); }
                catch (Exception exception)
                {
                    _monitor.Log($"radiance_dumpburst failed: {exception.Message}", LogLevel.Warn);
                    _burstFramesWanted = 0;
                    foreach (var frame in _burstFrames) frame.Dispose();
                    _burstFrames.Clear();
                    _burstName = null;
                }
            }
        }

        /// <summary>
        /// Draw the event SKIP button again, on top of the finished frame.
        ///
        /// <para>
        /// The button is not UI as far as this pipeline is concerned. The game draws it inside the
        /// WORLD frame (<c>Event.drawAboveAlwaysFrontLayer</c>), which is the image we capture and
        /// post-process, so every stage lands on it: over water it took the ripple's tint and the
        /// reflection, and it read as the surface covering the button. Tilt-shift already carries
        /// an event exception for the same reason, but that only fixed tilt-shift.
        /// </para>
        ///
        /// <para>
        /// Redrawn rather than masked out. Masking would leave a rectangle of untouched water
        /// around the button, which is a more obvious artifact than the tint was. Drawing the
        /// button again costs one sprite on event frames and puts it back exactly as the game
        /// wanted it: nothing is over the UI.
        /// </para>
        ///
        /// The bounds repeat <c>Event.skipBounds()</c> (private, so it is repeated rather than
        /// called) including its safe-area clamp, so a change to the game's layout shows up as the
        /// button being covered again rather than as a copy in the wrong corner.
        /// </summary>
        private void RedrawEventSkipButton(SpriteBatch spriteBatch, RenderTarget2D target)
        {
            Event? currentEvent = Game1.CurrentEvent;
            // Exactly the game's own draw condition, and nothing more. An earlier version also
            // bailed on ev.skipped, which the game does not test: pressing the button set it
            // immediately while the game kept drawing for several more frames, so the tinted copy
            // came back for those frames and the button read as sinking into the scene.
            if (currentEvent == null || !currentEvent.skippable
                || (Game1.options?.SnappyMenus ?? false) || (Game1.game1?.takingMapScreenshot ?? false)
                || Game1.mouseCursors == null)
                return;

            const int Scale = 4;
            var bounds = new Rectangle(Game1.viewport.Width - 22 * Scale - 8, Game1.viewport.Height - 64,
                22 * Scale, 15 * Scale);
            Utility.makeSafe(ref bounds);
            // Hover dim on RGB only: the game multiplies alpha too, which here would let the tinted
            // copy underneath show through the replacement.
            bool hover = bounds.Contains(Game1.getOldMouseX(), Game1.getOldMouseY());
            Color tint = hover ? new Color(0.5f, 0.5f, 0.5f, 1f) : Color.White;

            _device.SetRenderTarget(target);
            spriteBatch.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, SamplerState.PointClamp);
            spriteBatch.Draw(Game1.mouseCursors, new Vector2(bounds.X, bounds.Y), new Rectangle(205, 406, 22, 15),
                tint, 0f, Vector2.Zero, Scale, SpriteEffects.None, 0f);
            spriteBatch.End();
        }

        private void MaybeLogDiag()
        {
            if (_frameCount < 120) return;
            var builderReport = new System.Text.StringBuilder();
            for (int i = 0; i < _buildNames.Length; i++)
            {
                if (_buildMilliseconds[i] <= 0.01) continue;
                builderReport.Append($" {_buildNames[i]}={_buildMilliseconds[i]:0.0}ms(max {_buildMaxMilliseconds[i]:0.0})");
                _buildMilliseconds[i] = _buildMaxMilliseconds[i] = 0;
            }
            // Which full-screen passes ran this window, total CPU submission ms, worst single
            // frame, and how many of the window's frames included the pass. avg/frame is the
            // headline pass count the 1.5.0 perf work drives down.
            var passReport = new System.Text.StringBuilder();
            for (int i = 0; i < _stageNames.Length; i++)
            {
                if (_stageRunFrames[i] == 0) continue;
                passReport.Append($" {_stageNames[i]}={_stageMilliseconds[i]:0.0}ms(max {_stageMaxMilliseconds[i]:0.00}, {_stageRunFrames[i]}f)");
                _stageMilliseconds[i] = _stageMaxMilliseconds[i] = 0;
                _stageRunFrames[i] = 0;
            }
            _monitor.Log($"[diag] over {_frameCount} frames: applied={_appliedFrameCount}, skipped={_skippedNoTargetCount}, sizeChanges={_renderTargetResizeCount}, size={_lastViewportWidth}x{_lastViewportHeight}, "
                + $"apply avg={(_appliedFrameCount > 0 ? _performanceTotalMilliseconds / _appliedFrameCount : 0):0.00}ms max={_performanceMaxMilliseconds:0.00}ms | builders:{(builderReport.Length > 0 ? builderReport.ToString() : " none")}", LogLevel.Debug);
            if (_gpuProbeFrames > 0)
            {
                _monitor.Log($"[perf] gpu wall-clock over {_gpuProbeFrames} frames: avg={_gpuProbeTotalMilliseconds / _gpuProbeFrames:0.00}ms "
                    + $"max={_gpuProbeMaxMilliseconds:0.00}ms (whole frame, game draw included; 16.6ms is the 60fps budget)", LogLevel.Debug);
                _gpuProbeTotalMilliseconds = _gpuProbeMaxMilliseconds = 0;
                _gpuProbeFrames = 0;
            }
            _monitor.Log($"[perf] passes avg/frame={(_appliedFrameCount > 0 ? (double)_stageCountTotal / _appliedFrameCount : 0):0.0} at {_lastScaledWidth}x{_lastScaledHeight}"
                + $"{(_lastScaledWidth != _lastViewportWidth ? " (scaled)" : "")}:{(passReport.Length > 0 ? passReport.ToString() : " none")}", LogLevel.Debug);
            _stageCountTotal = 0;
            _frameCount = _appliedFrameCount = _skippedNoTargetCount = _renderTargetResizeCount = 0;
            _performanceTotalMilliseconds = _performanceMaxMilliseconds = 0;
        }

        // ---- stages --------------------------------------------------------

        private float _cloudDayFactor = 1f;
        // _cloudWeatherAmount (eased 1 clear to 0 overcast) lives in ScreenState: see
        // RenderPipeline.Screens.cs.
        /// <summary>0 under a clear sky .. 1 fully overcast — the inverse of
        /// <see cref="_cloudWeatherAmount"/>, read by the stage to reshape the cloud field into
        /// slow heavy mass instead of crisp banks.</summary>
        private float _cloudOvercastBlend;
        /// <summary>What is left of the cloud-shadow strength under a full overcast. Not zero:
        /// an overcast sky still varies, and cutting the effect outright reads as a bug.</summary>
        private const float OvercastCloudStrength = 0.45f;
        /// <summary>0 .. 1: how far the sky has closed in ahead of tomorrow's rain. Static because
        /// the colour grade's automatic mood is a static method and reads the same number the cloud
        /// stage does; there is one pipeline and one sky.</summary>
        private static float _stormWarningEased;
        /// <summary>Whether the mine level on screen has its fog up, for the report. A mist that
        /// does not appear and a level that was never foggy are the same picture.</summary>
        internal static bool MineAirIsThick;
        /// <summary>The middle of the close-in, and how long it takes. Centred at half past five
        /// with three hours of width, so it begins around four and is fully arrived by seven, and
        /// no single hour carries a visible change.</summary>
        private const int StormWarningCentreHhmm = 1730;
        private const float StormWarningHalfWidthMinutes = 90f;
        /// <summary>Vanilla's weather ids for tomorrow. There are no constants for these in 1.6:
        /// weather moved into Data/LocationContexts and the ids are plain strings, so the ones
        /// vanilla ships are written out here. An id from a weather mod that is none of these is
        /// simply not a storm as far as this is concerned, which is the safe way to be wrong.</summary>
        private static readonly string[] StormWarningWeatherIds = ["Rain", "Storm", "GreenRain", "Snow"];
        /// <summary>How much more of the ground is under cloud at a full close-in. A fifth on top of
        /// the player's own coverage, which is well short of the 0.32 a real overcast adds.</summary>
        private const float StormWarningExtraCoverage = 0.20f;

        /// <summary>How closed in the sky should be right now, before easing: the dial, held back
        /// until the afternoon, and only on a day whose tomorrow brings weather.</summary>
        private static float StormWarningTarget(ModConfig config)
        {
            if (config.StormWarningStrength <= 0.001f)
                return 0f;
            string tomorrow = Game1.weatherForTomorrow;
            if (string.IsNullOrEmpty(tomorrow))
                return 0f;
            bool weatherIsComing = false;
            foreach (string id in StormWarningWeatherIds)
                if (string.Equals(tomorrow, id, StringComparison.OrdinalIgnoreCase)) { weatherIsComing = true; break; }
            if (!weatherIsComing)
                return 0f;
            return config.StormWarningStrength * GameClock.RampAt(StormWarningCentreHhmm, StormWarningHalfWidthMinutes);
        }
        // The cloud stage's blurred density mask, kept in its OWN target so it survives
        // to the next frame — the scratch buffers it used to live in are rewritten by god rays
        // and bloom later in the same frame. The sun shafts read it one frame late (flood is
        // stage 0, clouds are stage 3), which for a mask that drifts a texel a second is
        // invisible; what it buys is shafts that die under a cloud and blaze at its sunward
        // edge, instead of the two effects being painted over each other as strangers.
        // Cross-frame RT — PreserveContents (CreateRenderTarget default) is load-bearing.
        // The field this describes lives in ScreenState now; see RenderPipeline.Screens.cs.
        // Tick _cloudMaskKeep was last written; the flood stage refuses a
        // stale mask (cloud stage off, or just faded out) rather than gating on old sky.
        // The field this describes lives in ScreenState now; see RenderPipeline.Screens.cs.
        // Viewport origin in world tiles when the kept mask was drawn, so the flood
        // stage can shift its sample by however far the camera moved since.
        // The field this describes lives in ScreenState now; see RenderPipeline.Screens.cs.
        // The opacity the kept mask was composited at (already carries day factor and
        // fade), so the shafts respect a faint moon-cloud faintly and a storm ceiling hard.
        // The field this describes lives in ScreenState now; see RenderPipeline.Screens.cs.
        // Eased coupling strength, so shafts do not pop when the cloud stage joins or
        // leaves the frame — same house rule as every other gate on this effect.
        // The field this describes lives in ScreenState now; see RenderPipeline.Screens.cs.
        // Eased effect amounts so nothing pops: day fog / night mist crossfade over time
        // of day AND ease when toggled; wading self-reflection fades at the water edge.
        // _wadingEase lives in ScreenState: it follows whether this screen's player stands in water.

        private readonly EffectParamCache _effectParameterCache = new();

        private EffectParameter? GetParam(Effect effect, string name) => _effectParameterCache.Get(effect, name);

        /// <summary>Draw one full-screen pass of <paramref name="effect"/> from
        /// <paramref name="source"/> into <paramref name="destination"/>. This was written twice,
        /// as Pass and as DrawFull, byte for byte the same; two names for one thing is two places
        /// for a future change to land in and one of them to be missed.</summary>
        private void Pass(SpriteBatch spriteBatch, Texture2D source, RenderTarget2D destination, Effect effect)
            => DrawFull(spriteBatch, source, destination, effect);

        /// <summary>Pass that ADDS onto what the target already holds — the multi-light god-ray
        /// accumulator (each light's beams sum into one buffer instead of overwriting it).</summary>
        private void PassAdd(SpriteBatch spriteBatch, Texture2D source, RenderTarget2D destination, Effect effect)
        {
            _device.SetRenderTarget(destination);
            spriteBatch.Begin(SpriteSortMode.Deferred, BlendState.Additive, SamplerState.LinearClamp, DepthStencilState.None, RasterizerState.CullNone, effect);
            spriteBatch.Draw(source, new Rectangle(0, 0, destination.Width, destination.Height), Color.White);
            spriteBatch.End();
        }

        private void DrawFull(SpriteBatch spriteBatch, Texture2D source, RenderTarget2D destination, Effect effect)
        {
            _device.SetRenderTarget(destination);
            spriteBatch.Begin(SpriteSortMode.Deferred, BlendState.Opaque, SamplerState.LinearClamp, DepthStencilState.None, RasterizerState.CullNone, effect);
            spriteBatch.Draw(source, new Rectangle(0, 0, destination.Width, destination.Height), Color.White);
            spriteBatch.End();
        }

        /// <summary>Whole-pass presence enforced OUTSIDE the shader: after the pass has drawn,
        /// blend the untouched source back over the result at 1-presence.
        /// <para>
        /// The in-shader Presence uniform was measured doing nothing: the water pass held its
        /// full 0.920 gain with the fade at 0.02 (compiled GLSL shows the mix in place, so the
        /// value is not arriving — water.effect sits at the edge of the profile's constant limits,
        /// the same shader that overflows X4505 on the DX profile). water.effect also has two early
        /// RETURNs the tail mix can never cover, one of which darkens shoreline LAND by 8% with
        /// no gate at all. A SpriteBatch blend after the pass covers every term, both exits, and
        /// any register-mapping trouble, because it never enters the shader.
        /// </para>
        /// The weight is carried by the BLEND FACTOR, not by the drawn alpha. AlphaBlend computes
        /// dest = drawn.rgb + dest.rgb*(1 - drawn.a), and drawn.a is the source texture's own alpha
        /// times the tint - which is not 1 across these targets. Where it was low the second term
        /// failed to remove the pass, so the source was ADDED on top of it instead of mixed with
        /// it: measured at presence 0.10 the water pass came out 1.30x brighter than its input,
        /// and since that presence rises and falls as the player walks toward and away from water,
        /// it read as the picture flashing while walking. BlendFactor ignores alpha entirely.</summary>
        private void BlendBackSource(SpriteBatch spriteBatch, Texture2D source, RenderTarget2D destination, float presence)
        {
            if (presence >= 0.999f)
                return;
            _device.SetRenderTarget(destination);
            spriteBatch.Begin(SpriteSortMode.Deferred, LerpBlend(1f - presence), SamplerState.PointClamp);
            spriteBatch.Draw(source, new Rectangle(0, 0, destination.Width, destination.Height), Color.White);
            spriteBatch.End();
        }

        private readonly Dictionary<int, BlendState> _lerpBlends = [];

        /// <summary>dest = drawn*k + dest*(1-k), with k in the blend factor so the source
        /// texture's alpha never enters the arithmetic. Quantised to 1/255 and cached, because a
        /// BlendState cannot be modified once the device has bound it.</summary>
        private BlendState LerpBlend(float weight)
        {
            int quantised = MathHelper.Clamp((int)Math.Round(weight * 255f), 0, 255);
            if (!_lerpBlends.TryGetValue(quantised, out BlendState? blendState))
            {
                float factor = quantised / 255f;
                blendState = new BlendState
                {
                    ColorSourceBlend = Blend.BlendFactor,
                    ColorDestinationBlend = Blend.InverseBlendFactor,
                    AlphaSourceBlend = Blend.BlendFactor,
                    AlphaDestinationBlend = Blend.InverseBlendFactor,
                    BlendFactor = new Color(factor, factor, factor, factor),
                };
                _lerpBlends[quantised] = blendState;
            }
            return blendState;
        }

        public void Dispose()
        {
            // The other screens' kept windows and caches first — the fields below only hold
            // whichever screen happened to be loaded when this was called.
            ReleaseScreenStates();
            DisposeRiverFlowMaps();
            _mirrorSceneCache?.Dispose(); _mirrorSceneCache = null;
            _waterSignedDistanceTexture?.Dispose(); _waterSignedDistanceTexture = null;
            _waterRealShoreDistanceTexture?.Dispose(); _waterRealShoreDistanceTexture = null;
            _waterPlungeChurnTexture?.Dispose(); _waterPlungeChurnTexture = null;
            _waterMaskSpare?.Dispose(); _waterMaskSpare = null;
            _waterSignedDistanceSpare?.Dispose(); _waterSignedDistanceSpare = null;
            _waterRealShoreDistanceSpare?.Dispose(); _waterRealShoreDistanceSpare = null;
            _waterPlungeChurnSpare?.Dispose(); _waterPlungeChurnSpare = null;
            _occluderMaskSpare?.Dispose(); _occluderMaskSpare = null;
            _wetSuitabilityTexture?.Dispose(); _wetSuitabilityTexture = null;
            _wetSuitabilitySpare?.Dispose(); _wetSuitabilitySpare = null;
            _wetSuitabilityUploaded = null;
            foreach (var kept in _surfaceClassTextures.Values)
                kept.Texture?.Dispose();
            _surfaceClassTextures.Clear();
            _neutralSurfaceTexture?.Dispose(); _neutralSurfaceTexture = null;
            _fallDistanceFarTexture?.Dispose(); _fallDistanceFarTexture = null;
            _sceneRenderTarget?.Dispose(); _fullResolutionPingA?.Dispose(); _fullResolutionPingB?.Dispose(); _halfResolutionScratchA?.Dispose(); _halfResolutionScratchB?.Dispose(); _cloudMaskKeep?.Dispose(); _cloudMaskKeep = null; _waterMask?.Dispose(); _occluderMask?.Dispose(); _floodOccluderMask?.Dispose(); _luminanceRenderTarget?.Dispose(); _noiseTexture?.Dispose(); _noiseTexture = null;
            _spriteMaskRenderTarget?.Dispose(); _spriteMaskSpriteBatch?.Dispose(); _rainbowScratch?.Dispose(); _rainbowScratch = null;
            _floodOccluderBaseTexture?.Dispose(); _floodOccluderBaseSpare?.Dispose(); _floodOccluderBaseSpare = null; _floodOccluderSpriteBatch?.Dispose();
            for (int i = 0; i < _floodOccluderSoft.Length; i++) { _floodOccluderSoft[i]?.Dispose(); _floodOccluderSoft[i] = null; }
            _floodOccluderBaseTexture = null; _floodOccluderSpriteBatch = null;
            _maskDebugTexture?.Dispose(); _maskDebugTexture = null;
            _bloom?.Dispose(); _colorGrade?.Dispose(); _fogEffect?.Dispose(); _cloudShadow?.Dispose(); _tiltShift?.Dispose();
            _floodApply?.Dispose(); _floodApply = null;
            _water?.Dispose(); _finishing?.Dispose(); _lighting?.Dispose(); _floodEffect?.Dispose(); _flood.Dispose(); _cascadesEffect?.Dispose(); _cascades.Dispose(); _normalsEffect?.Dispose(); _sheetNormals.Dispose(); _normalRenderTarget?.Dispose(); _normalRenderTarget = null; _flatNormalTexture?.Dispose(); _flatNormalTexture = null; _reliefReplayEffect?.Dispose(); _reliefReplayEffect = null; _reliefVertexPath?.Dispose(); _reliefVertexPath = null; SheetUpscaler.Dispose(); SpriteFlushPath.Dispose(); _normalSpriteBatch?.Dispose(); _normalSpriteBatch = null;
            _heatMapTexture?.Dispose();
            _heatMapSpare?.Dispose(); _heatMapSpare = null;
            _sceneRenderTarget = _fullResolutionPingA = _fullResolutionPingB = _halfResolutionScratchA = _halfResolutionScratchB = null;
            ReleaseSoftEffectTargets();
            ReleaseWindowGlass();
            _waterMask = null; _occluderMask = null; _floodOccluderMask = null; _luminanceRenderTarget = null;
            _spriteMaskRenderTarget = null; _spriteMaskSpriteBatch = null;
            _bloom = _colorGrade = _fogEffect = _cloudShadow = _tiltShift = _water = _finishing = _lighting = _floodEffect = _cascadesEffect = _normalsEffect = null;
            _effectParameterCache.Clear(); // parameter cache keys pin the disposed Effects otherwise
            _particles?.Dispose(); _particles = null;
            _labelDiffTexture?.Dispose(); _labelDiffTexture = null;
            _channelViewTexture?.Dispose(); _channelViewTexture = null;
            if (ReferenceEquals(Current, this)) Current = null;
        }
    }
}
