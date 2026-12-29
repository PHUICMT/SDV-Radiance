using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using StardewValley;

namespace SDVRadiance
{
    /// <summary>
    /// The mod's own particles: a fixed pool of world-space sprites, stepped on the processor and
    /// drawn in two groups by <see cref="RenderPipeline"/>.
    ///
    /// <para>
    /// The pool is allocated once and never grows. Every particle lives in WORLD pixels, not
    /// screen pixels, which is the opposite of how the game does its own weather debris
    /// (<c>Game1.updateDebrisWeatherForMovement</c> shifts every item by the camera delta each
    /// frame and wraps it at the screen edge). World space costs nothing extra and means a petal
    /// stays where it was when the camera turns around, which is the whole difference between
    /// something drifting through a place and something painted on the window.
    /// </para>
    ///
    /// <para>
    /// Two groups, because a <see cref="SpriteBatch"/> carries one blend state per Begin and the
    /// two halves need different ones. AMBIENT particles (petals, motes, leaves) are alpha-blended
    /// into the game's own frame before the effect chain reads it, so they are lit, rippled,
    /// bloomed and graded exactly like map pixels. EMISSIVE particles (sparks, fireflies) are
    /// added on top of the lighting stage's own output, because anything drawn before that stage
    /// is multiplied by the lightmap, and a firefly multiplied by a dark field is not a firefly.
    /// </para>
    ///
    /// <para>
    /// Nothing here reads the clock directly. The pipeline hands in the tick, and while
    /// <see cref="Determinism.Frozen"/> is set it stops handing in new ones, so a frozen capture
    /// is the same picture twice. That is not a nicety: the verification harness compares captures
    /// byte for byte, and a system that keeps moving under it makes every future comparison
    /// meaningless.
    /// </para>
    /// </summary>
    internal sealed class ParticleSystem : IDisposable
    {
        /// <summary>Which shape in the atlas a particle draws with.</summary>
        internal enum AtlasCell
        {
            /// <summary>A wide soft halo. Fireflies, lamp motes, anything whose light is the point.</summary>
            SoftGlow = 0,
            /// <summary>A small hot dot with a hard-ish edge. Embers and lava sparks.</summary>
            Spark,
            /// <summary>A faint speck. Dust in a sunbeam.</summary>
            Mote,
            /// <summary>A teardrop, wide at one end and pointed at the other. Cherry blossom.</summary>
            Petal,
            /// <summary>A lens shape, pointed at both ends. Autumn leaves.</summary>
            Leaf,
            /// <summary>A coloured arc standing on the cell's bottom edge, red outside to violet
            /// inside, fading at its feet. The only cell that carries colour of its own: a rainbow
            /// is not a tint on a shape, it IS the colour. Drawn once per waterfall, not spawned.</summary>
            Rainbow,
            /// <summary>A ball of dry twigs, drawn in white and tinted the colour of the desert.
            /// Rolls along the ground, a tumbleweed.</summary>
            Tumbleweed,
            /// <summary>Not in the atlas: the game's own debris art (a petal or a leaf from
            /// Cursors, with its ten frames of turning over), so the mod's leaves are the game's
            /// leaves, in whatever art a recolour gives them. Drawn in a pass of its own, point
            /// sampled like the game draws it.</summary>
            GameLeaf,
        }

        /// <summary>
        /// How many particles may exist at once, over every emitter and both groups together.
        ///
        /// <para>This is a hard ceiling rather than a target. The cost of a particle is one quad,
        /// so five hundred of them is noise against a two-million-pixel frame; the cost of an
        /// UNBOUNDED emitter is a report we cannot answer, and this mod already has fourteen of
        /// those about frame rate. A refused spawn is counted, so a scene that keeps hitting the
        /// ceiling says so in the diagnostic instead of quietly thinning out.</para>
        /// </summary>
        internal const int Capacity = 512;

        /// <summary>Ticks the simulation will catch up in one call. A frame lost to a load screen
        /// or an alt-tab must not teleport every particle across the map: past this the pool skips
        /// the missing time rather than integrating it.</summary>
        private const int MaxCatchUpSteps = 4;

        private const float SecondsPerStep = 1f / 60f;

        /// <summary>Share of a particle's life spent fading in, and out. House rule: nothing pops,
        /// and that goes for a single mote as much as for a whole stage.</summary>
        private const float FadeInShare = 0.15f;
        private const float FadeOutShare = 0.35f;

        private const int AtlasCellCount = 7;
        private const int AtlasCellSizePixels = 32;

        /// <summary>
        /// Plain addition for art that is already premultiplied.
        ///
        /// <para><see cref="BlendState.Additive"/> multiplies the source by its own alpha first,
        /// which is right for straight-alpha art and wrong for ours: the atlas has the alpha folded
        /// into the colour already, so multiplying again squares it and the faint end of every fade
        /// disappears. One and One adds what is there.</para>
        /// </summary>
        internal static readonly BlendState PremultipliedAdditive = new()
        {
            ColorSourceBlend = Blend.One,
            ColorDestinationBlend = Blend.One,
            AlphaSourceBlend = Blend.One,
            AlphaDestinationBlend = Blend.One,
            Name = "RadianceParticlesAdditive",
        };

        private struct Particle
        {
            internal Vector2 WorldPosition;
            internal Vector2 WorldVelocity;          // world pixels per second
            internal float AgeSeconds;
            internal float LifetimeSeconds;
            internal float SizePixels;               // drawn width and height, before the render scale
            internal float Rotation;
            internal float RotationPerSecond;
            internal float FallPixelsPerSecondSquared;
            internal float DragPerSecond;            // share of speed shed each second
            // Sideways wander that reverses, so a mote drifts about in the air instead of
            // falling in a straight line. Dust does not fall; it hangs and is pushed around.
            internal float SwayPixelsPerSecond;
            internal float SwayPhase;
            internal float SwayPerSecond;
            internal Color Tint;
            internal AtlasCell Cell;
            internal bool Emissive;
            /// <summary>Drawn in the GAME'S own sorted world batch at its own depth, rather than
            /// in the pool's pass over the finished frame. A pass over a finished frame does not
            /// know what is in front of what, so dust kicked up behind somebody was painted over
            /// them. Anything that lies ON the ground, beside things that stand on it, belongs
            /// here; anything in the air does not.</summary>
            internal bool Ground;
            /// <summary>For <see cref="AtlasCell.GameLeaf"/>: the row of the game's debris art in
            /// Cursors (1184 spring petals, 1200 summer leaves, 1216 autumn leaves), and where in
            /// its turning-over this one starts.</summary>
            internal int ArtRow;
            internal float ArtClockOffset;
            /// <summary>A bounce along the ground: how high, and how many hops a second.</summary>
            internal float HopHeight;
            internal float HopPerSecond;
            /// <summary>A turn about the particle's own position, which is the foot of a whirlwind:
            /// how far out, how much further out each second, how fast round, and how far up it
            /// has risen. The orbit is squashed into the ground's perspective.</summary>
            internal float OrbitRadius;
            internal float OrbitGrowPerSecond;
            internal float OrbitAngle;
            internal float OrbitPerSecond;
            internal float Height;
            internal float RisePerSecond;
        }

        private readonly Particle[] _pool = new Particle[Capacity];
        private int _liveCount;

        /// <summary>Seeded from a constant rather than from the clock: two runs of the same scene
        /// then spawn the same particles, which is what lets a frozen capture be compared with one
        /// taken in a different session.</summary>
        private readonly Random _random = new(20260819);

        private Texture2D? _atlas;
        private int _lastSimulatedTick = int.MinValue;
        private int _testFountainTicksLeft;

        internal int LiveCount => _liveCount;

        /// <summary>Spawns turned away because the pool was full, since the last report. A scene
        /// that is thinning out because it hit the ceiling looks exactly like a scene with a quiet
        /// emitter until something counts this.</summary>
        internal int SpawnsRefused { get; private set; }

        internal bool AtlasReady => _atlas != null;

        /// <summary>A number from 0 to 1 from the pool's own seeded source. Emitters ask for their
        /// randomness here rather than keeping their own, so one seed reproduces a whole scene.</summary>
        internal float RandomUnit() => (float)_random.NextDouble();

        internal float RandomBetween(float low, float high) => low + (high - low) * (float)_random.NextDouble();

        /// <summary>Where the glowing particles have gathered, as a world centre, a colour and a
        /// weight, one entry per cell of <paramref name="cellSizePixels"/>.
        ///
        /// <para>Grouped rather than taken one at a time on purpose. A single ember is a speck and
        /// lights nothing; forty of them over a hearth are a fire, and it is the fire that lights
        /// the wall. Binning to a grid finds those gatherings without anything having to be told
        /// which emitter made them, so a new emissive emitter lights its surroundings the day it
        /// is written and nothing has to be wired up for it.</para>
        ///
        /// <para>Weight is alpha times size: what a particle contributes to what the eye sees, so
        /// a cluster that is fading gives up its light as it goes rather than at the end.</para>
        /// </summary>
        internal void GatherEmissiveClusters(float cellSizePixels, int maximum,
            List<(Vector2 Centre, Vector3 Colour, float Weight)> into)
        {
            into.Clear();
            if (_liveCount == 0 || maximum <= 0 || cellSizePixels < 1f)
                return;
            _clusterCells.Clear();
            for (int i = 0; i < _liveCount; i++)
            {
                ref Particle particle = ref _pool[i];
                if (!particle.Emissive)
                    continue;
                float weight = particle.Tint.A / 255f * particle.SizePixels;
                if (weight <= 0.01f)
                    continue;
                long key = (int)Math.Floor(particle.WorldPosition.X / cellSizePixels) * 100003L
                         + (int)Math.Floor(particle.WorldPosition.Y / cellSizePixels);
                _clusterCells.TryGetValue(key, out var cell);
                cell.Position += particle.WorldPosition * weight;
                cell.Colour += new Vector3(particle.Tint.R, particle.Tint.G, particle.Tint.B) / 255f * weight;
                cell.Weight += weight;
                _clusterCells[key] = cell;
            }
            foreach (var cell in _clusterCells.Values)
            {
                if (cell.Weight <= 0.01f)
                    continue;
                into.Add((cell.Position / cell.Weight, cell.Colour / cell.Weight, cell.Weight));
            }
            into.Sort((left, right) => right.Weight.CompareTo(left.Weight));
            if (into.Count > maximum)
                into.RemoveRange(maximum, into.Count - maximum);
        }

        /// <summary>Reused by <see cref="GatherEmissiveClusters"/> so a per-frame walk of the pool
        /// allocates nothing.</summary>
        private readonly Dictionary<long, (Vector2 Position, Vector3 Colour, float Weight)> _clusterCells = [];

        internal ParticleSystem(GraphicsDevice device)
        {
            _atlas = BuildAtlas(device);
        }

        // ---- the pool ----

        /// <summary>Add one particle. Returns false when the pool is full, which is a refusal and
        /// not an error: the ceiling is the feature.</summary>
        internal bool Spawn(AtlasCell cell, Vector2 worldPosition, Vector2 worldVelocity,
                            float lifetimeSeconds, float sizePixels, Color tint, bool emissive,
                            float fallPixelsPerSecondSquared = 0f, float dragPerSecond = 0f,
                            float rotationPerSecond = 0f,
                            float swayPixelsPerSecond = 0f, float swayPerSecond = 0f,
                            bool ground = false, int artRow = 0,
                            float hopHeight = 0f, float hopPerSecond = 0f,
                            float orbitRadius = 0f, float orbitGrowPerSecond = 0f, float orbitPerSecond = 0f,
                            float risePerSecond = 0f)
        {
            if (_liveCount >= Capacity) { SpawnsRefused++; return false; }
            ref Particle particle = ref _pool[_liveCount++];
            particle.WorldPosition = worldPosition;
            particle.WorldVelocity = worldVelocity;
            particle.AgeSeconds = 0f;
            particle.LifetimeSeconds = Math.Max(0.05f, lifetimeSeconds);
            particle.SizePixels = Math.Max(1f, sizePixels);
            particle.Rotation = (float)(_random.NextDouble() * Math.PI * 2.0);
            particle.RotationPerSecond = rotationPerSecond;
            particle.FallPixelsPerSecondSquared = fallPixelsPerSecondSquared;
            particle.DragPerSecond = dragPerSecond;
            particle.SwayPixelsPerSecond = swayPixelsPerSecond;
            particle.SwayPerSecond = swayPerSecond;
            particle.SwayPhase = (float)(_random.NextDouble() * Math.PI * 2.0);
            particle.Tint = tint;
            particle.Cell = cell;
            particle.Emissive = emissive;
            particle.Ground = ground;
            particle.ArtRow = artRow;
            particle.ArtClockOffset = (float)_random.NextDouble() * 1.8f;
            particle.HopHeight = hopHeight;
            particle.HopPerSecond = hopPerSecond;
            particle.OrbitRadius = orbitRadius;
            particle.OrbitGrowPerSecond = orbitGrowPerSecond;
            particle.OrbitAngle = (float)(_random.NextDouble() * Math.PI * 2.0);
            particle.OrbitPerSecond = orbitPerSecond;
            particle.Height = 0f;
            particle.RisePerSecond = risePerSecond;
            return true;
        }

        /// <summary>Where a particle is drawn against where it is: round its whirlwind, up off the
        /// ground, or partway through a hop.</summary>
        private static Vector2 DrawOffset(in Particle particle)
        {
            Vector2 offset = Vector2.Zero;
            if (particle.OrbitPerSecond != 0f)
                offset += new Vector2((float)Math.Cos(particle.OrbitAngle) * particle.OrbitRadius,
                    (float)Math.Sin(particle.OrbitAngle) * particle.OrbitRadius * 0.35f - particle.Height);
            if (particle.HopHeight > 0f)
                offset.Y -= Math.Abs((float)Math.Sin(particle.AgeSeconds * particle.HopPerSecond * Math.PI)) * particle.HopHeight;
            return offset;
        }

        internal void Clear()
        {
            _liveCount = 0;
            _testFountainTicksLeft = 0;
        }

        /// <summary>Run the debug fountain at the player for this many ticks. The one emitter that
        /// exists before any real one does, so the two draw paths can be seen working on their own
        /// before anything decides when a petal should appear.</summary>
        internal void StartTestFountain(int ticks) => _testFountainTicksLeft = Math.Max(0, ticks);

        internal bool TestFountainRunning => _testFountainTicksLeft > 0;

        /// <summary>
        /// Step the pool up to <paramref name="tick"/>. Returns false when this tick has already
        /// been stepped, which is what keeps a split screen from simulating twice a frame: the
        /// pipeline runs once per screen, and the world only happens once.
        /// </summary>
        internal bool AdvanceTo(int tick, float spawnDensity)
        {
            if (tick == _lastSimulatedTick)
                return false;
            int steps = _lastSimulatedTick == int.MinValue
                ? 1
                : Math.Clamp(tick - _lastSimulatedTick, 1, MaxCatchUpSteps);
            _lastSimulatedTick = tick;
            for (int i = 0; i < steps; i++)
                Step(spawnDensity);
            return true;
        }

        private void Step(float spawnDensity)
        {
            if (_testFountainTicksLeft > 0)
            {
                _testFountainTicksLeft--;
                SpawnTestFountain(spawnDensity);
            }

            for (int i = 0; i < _liveCount; )
            {
                ref Particle particle = ref _pool[i];
                particle.AgeSeconds += SecondsPerStep;
                if (particle.AgeSeconds >= particle.LifetimeSeconds)
                {
                    // Swap-remove: order carries no meaning here, and compacting the array would
                    // cost a move per survivor every step for nothing.
                    _pool[i] = _pool[--_liveCount];
                    continue;
                }
                particle.WorldVelocity.Y += particle.FallPixelsPerSecondSquared * SecondsPerStep;
                if (particle.DragPerSecond > 0f)
                    particle.WorldVelocity *= Math.Max(0f, 1f - particle.DragPerSecond * SecondsPerStep);
                particle.WorldPosition += particle.WorldVelocity * SecondsPerStep;
                if (particle.SwayPixelsPerSecond > 0f)
                {
                    particle.SwayPhase += particle.SwayPerSecond * SecondsPerStep;
                    particle.WorldPosition.X += (float)Math.Sin(particle.SwayPhase)
                                              * particle.SwayPixelsPerSecond * SecondsPerStep;
                }
                particle.Rotation += particle.RotationPerSecond * SecondsPerStep;
                if (particle.OrbitPerSecond != 0f)
                {
                    particle.OrbitAngle += particle.OrbitPerSecond * SecondsPerStep;
                    particle.OrbitRadius += particle.OrbitGrowPerSecond * SecondsPerStep;
                    particle.Height += particle.RisePerSecond * SecondsPerStep;
                }
                i++;
            }
        }

        /// <summary>Both groups at once, on purpose: the point of the debug emitter is to show
        /// whether BOTH draw paths reached the screen, and one fountain that is half petals and
        /// half sparks answers that in a single glance.</summary>
        private void SpawnTestFountain(float spawnDensity)
        {
            Farmer? player = Game1.player;
            if (player == null) return;
            Vector2 origin = player.Position + new Vector2(32f, 24f);
            int perTick = Math.Max(1, (int)Math.Round(3f * Math.Max(0.05f, spawnDensity)));
            for (int i = 0; i < perTick; i++)
            {
                float sideways = (float)(_random.NextDouble() * 2.0 - 1.0) * 90f;
                float upward = -200f - (float)_random.NextDouble() * 120f;
                bool emissive = i % 3 == 2;
                if (emissive)
                    Spawn(AtlasCell.Spark, origin, new Vector2(sideways, upward),
                        lifetimeSeconds: 1.4f, sizePixels: 10f,
                        tint: new Color(255, 190, 110), emissive: true,
                        fallPixelsPerSecondSquared: 210f, dragPerSecond: 0.6f);
                else
                    Spawn(AtlasCell.Petal, origin, new Vector2(sideways * 0.7f, upward * 0.8f),
                        lifetimeSeconds: 2.2f, sizePixels: 14f,
                        tint: new Color(255, 205, 225), emissive: false,
                        fallPixelsPerSecondSquared: 170f, dragPerSecond: 0.8f,
                        rotationPerSecond: (float)(_random.NextDouble() * 2.4 - 1.2));
            }
        }

        // ---- drawing ----

        /// <summary>
        /// Draw one group into whatever target and batch the caller has open. Returns how many
        /// sprites actually reached the batch, which is not the same as how many were asked for:
        /// a counter that counts attempts rather than survivors reads full while the screen is
        /// empty, and that has already cost one session.
        /// </summary>
        /// <param name="screenOffsetPixels">Where this screen's viewport sits inside the window.
        /// Zero while drawing into the game's own frame, since the device viewport is already the
        /// split-screen one there; the chain's buffers cover the whole window, so a second screen
        /// has to be pushed across by hand.</param>
        /// <param name="pixelScale">Window pixels to target pixels. Below one whenever the render
        /// scale is, so a particle softens with the scene rather than sitting crisp on top of a
        /// blurred one.</param>
        /// <param name="worldLight">What the game's own lightmap already did to everything around
        /// this particle, which it cannot do to the particle itself: by the time we are handed the
        /// frame that has happened. <see cref="WorldLight.Untouched"/> for the emissive group, which
        /// is supposed to be its own light and not something the night can take away.</param>
        /// <summary>The water's own surface wave, handed to the particles so a leaf can be bent by
        /// the same field that bends it when it crosses a pond.
        ///
        /// <para>
        /// The numbers are not a look-alike: they are the pond ripple out of water.fx, the same
        /// frequencies against the same world-tile coordinate and the same clock, with its UV
        /// amplitude turned into screen pixels. A leaf drifting over the shoreline is therefore bent
        /// by one continuous field the whole way across, rather than changing character at the
        /// water's edge.
        /// </para></summary>
        internal readonly struct SurfaceWave
        {
            /// <summary>0 leaves the sprite flat; 1 bends it exactly as much as the water does.</summary>
            internal readonly float Amount;
            internal readonly float Time;
            /// <summary>The ripple's UV amplitude, already in screen pixels.</summary>
            internal readonly Vector2 AmplitudePixels;

            internal SurfaceWave(float amount, float time, Vector2 amplitudePixels)
            {
                Amount = amount;
                Time = time;
                AmplitudePixels = amplitudePixels;
            }

            internal bool Bends => Amount > 0.001f && (AmplitudePixels.X > 0f || AmplitudePixels.Y > 0f);

            /// <summary>Where the surface pushes a point standing at this world pixel. Straight out
            /// of water.fx: pond ripple, world-tile coordinates, x from the y wave and y from the x
            /// wave, so the two never line up into one direction.</summary>
            internal Vector2 OffsetAt(Vector2 worldPixels)
            {
                float tileX = worldPixels.X / 64f, tileY = worldPixels.Y / 64f;
                float acrossWave = (float)(Math.Sin(tileY * 6.3 + Time * 6.0)
                                         + 0.5 * Math.Sin(tileX * 4.1 - Time * 4.0));
                float downWave = (float)(Math.Cos(tileX * 5.7 - Time * 5.0)
                                       + 0.5 * Math.Cos(tileY * 4.7 + Time * 3.5));
                return new Vector2(acrossWave * AmplitudePixels.X, downWave * AmplitudePixels.Y) * Amount;
            }
        }

        /// <summary>How many bands a bent leaf is drawn in. The wave turns over about every half
        /// tile, and a leaf is half a tile across, so eight bands carry roughly one crest from end
        /// to end: fewer and the bend reads as two stiff halves hinged in the middle. It is eight
        /// draws instead of one for a leaf, and only for leaves.</summary>
        private const int SurfaceWaveBands = 8;

        /// <summary>
        /// What the night does to a particle the game's own lighting never reached.
        ///
        /// <para>The game darkens its world by taking its lightmap away from the picture (reverse
        /// subtract, the light times itself), not by multiplying it, so a dark leaf loses more of
        /// itself than a pale one. <see cref="TakenAway"/> is that amount, and the share of the
        /// colour it leaves is worked out against the colour the particle actually shows: its tint,
        /// times the art's own average colour for the game's leaf art. A leaf in the air then ends
        /// up as dark as the same leaf lying on the ground under it. Darkened by a clock curve
        /// instead, it went black over ground the game had left bright (reported by Elacro with a
        /// picture).</para>
        ///
        /// <para><see cref="Multiply"/> is that clock curve, kept as a dial for anyone who liked
        /// the darker look.</para>
        /// </summary>
        internal readonly struct WorldLight
        {
            internal static readonly WorldLight Untouched = new(Vector3.Zero, Vector3.One);

            private static readonly Vector3 Luminance = new(0.299f, 0.587f, 0.114f);

            /// <summary>How far a particle keeps its own hue while it darkens. The night takes red and
            /// green away and leaves the blue, which over a whole field reads as night, but a petal is one
            /// flat pink and came out plain blue (reported by iDectivers with a video). It ends up exactly
            /// as dark as the game's rule makes it, with most of its colour still its own.</summary>
            private const float HueKept = 0.7f;

            internal readonly Vector3 TakenAway;
            internal readonly Vector3 Multiply;

            internal WorldLight(Vector3 takenAway, Vector3 multiply)
            {
                TakenAway = takenAway;
                Multiply = multiply;
            }

            /// <summary>The premultiplied tint to draw with, from the particle's own tint and fade.</summary>
            internal Color Apply(Color tint, float alpha, Vector3 artColour)
            {
                Vector3 shown = tint.ToVector3() * artColour;
                Vector3 kept = Vector3.Max(shown - TakenAway, Vector3.Zero);
                float shownBrightness = Vector3.Dot(shown, Luminance);
                if (shownBrightness > 1e-4f)
                    kept = Vector3.Lerp(kept, shown * (Vector3.Dot(kept, Luminance) / shownBrightness), HueKept);
                Vector3 scale = new Vector3(ShareKept(kept.X, shown.X), ShareKept(kept.Y, shown.Y),
                                            ShareKept(kept.Z, shown.Z)) * Multiply;
                Color faded = tint * alpha;
                return new Color((byte)(faded.R * scale.X), (byte)(faded.G * scale.Y), (byte)(faded.B * scale.Z), faded.A);
            }

            private static float ShareKept(float kept, float shown) => shown > 1e-4f ? kept / shown : 0f;
        }

        private readonly Dictionary<int, Vector3> _gameLeafArtColours = [];
        private Texture2D? _gameLeafArtSheet;

        /// <summary>The average colour of one row of the game's leaf art, its first frame, read
        /// once per row and again only when the sheet itself is replaced.</summary>
        private Vector3 GameLeafArtColour(int artRow)
        {
            Texture2D sheet = Game1.mouseCursors;
            if (!ReferenceEquals(sheet, _gameLeafArtSheet))
            {
                _gameLeafArtColours.Clear();
                _gameLeafArtSheet = sheet;
            }
            if (_gameLeafArtColours.TryGetValue(artRow, out Vector3 colour))
                return colour;
            colour = Vector3.One;
            try
            {
                var pixels = new Color[16 * 16];
                sheet.GetData(0, new Rectangle(352, artRow, 16, 16), pixels, 0, pixels.Length);
                Vector3 sum = Vector3.Zero;
                float coverage = 0f;
                foreach (Color pixel in pixels)
                {
                    // The sheet is premultiplied, so the colours sum straight and the coverage divides out.
                    sum += pixel.ToVector3();
                    coverage += pixel.A / 255f;
                }
                if (coverage > 0f)
                    colour = Vector3.Clamp(sum / coverage, Vector3.Zero, Vector3.One);
            }
            catch (Exception)
            {
                // A sheet that cannot be read back is lit as if the art were white.
            }
            _gameLeafArtColours[artRow] = colour;
            return colour;
        }

        /// <summary>
        /// Draw the GROUND particles into the batch the game has open on its sorted world, each at
        /// its own depth, so the things standing on the ground cover the things lying on it.
        ///
        /// <para>This is the same move the watered-soil sparkle had to make. A pass over the
        /// finished frame can only paint over what is already there, and dust kicked up behind a
        /// walker is behind them: it has to be sorted, not stamped. The game sorts a world sprite
        /// by its foot position over ten thousand, so a puff uses its own world Y and lands among
        /// the characters exactly where it belongs.</para>
        ///
        /// <para>No screen offset and no pixel scale here, unlike the pool's own pass: this batch
        /// is the world's, in the world's own coordinates.</para>
        /// </summary>
        internal int DrawGround(SpriteBatch spriteBatch, float systemPresence, WorldLight worldLight)
        {
            if (_atlas == null || systemPresence <= 0f || _liveCount == 0)
                return 0;
            var viewportTopLeft = new Vector2(Game1.viewport.X, Game1.viewport.Y);
            float viewportWidth = Game1.viewport.Width, viewportHeight = Game1.viewport.Height;
            var origin = new Vector2(AtlasCellSizePixels * 0.5f);
            int drawn = 0;
            for (int i = 0; i < _liveCount; i++)
            {
                ref Particle particle = ref _pool[i];
                if (!particle.Ground)
                    continue;
                float alpha = Presence(particle) * systemPresence;
                if (alpha <= 0.004f)
                    continue;
                Vector2 fromCamera = particle.WorldPosition - viewportTopLeft;
                float margin = particle.SizePixels;
                if (fromCamera.X < -margin || fromCamera.X > viewportWidth + margin
                    || fromCamera.Y < -margin || fromCamera.Y > viewportHeight + margin)
                    continue;
                Color tint = worldLight.Apply(particle.Tint, alpha, Vector3.One);
                float scale = particle.SizePixels / AtlasCellSizePixels;
                // Sorted by where it touches the ground, like everything the game draws: for a
                // rolling ball that is the bottom of the ball, not its middle, or whatever stands
                // on the ground just below its middle drew over its lower half.
                float footY = particle.WorldPosition.Y + (particle.HopHeight > 0f ? particle.SizePixels * 0.45f : 0f);
                float depth = Math.Clamp(footY / 10000f, 0f, 1f);
                if (particle.Cell == AtlasCell.GameLeaf)
                {
                    if (Game1.mouseCursors != null)
                    {
                        int step = (int)((particle.AgeSeconds + particle.ArtClockOffset) * 10f) % 18;
                        int frame = step < 10 ? step : 18 - step;
                        spriteBatch.Draw(Game1.mouseCursors, fromCamera + DrawOffset(particle), new Rectangle(352 + frame * 16, particle.ArtRow, 16, 16),
                            tint, 0f, new Vector2(8f, 8f), particle.SizePixels / 16f, SpriteEffects.None, depth);
                        drawn++;
                    }
                    continue;
                }
                if (particle.HopHeight > 0f)
                {
                    // Its own shadow on the sand, flat under it and smaller while it is up.
                    float lift = Math.Abs((float)Math.Sin(particle.AgeSeconds * particle.HopPerSecond * Math.PI));
                    var shadowFoot = fromCamera + new Vector2(0f, particle.SizePixels * 0.42f);
                    spriteBatch.Draw(_atlas, shadowFoot, CellSource(AtlasCell.SoftGlow), Color.Black * (0.32f * alpha * (1f - 0.4f * lift)),
                        0f, origin, new Vector2(scale * (0.95f - 0.25f * lift), scale * 0.28f), SpriteEffects.None, Math.Max(0f, depth - 0.000002f));
                }
                spriteBatch.Draw(_atlas, fromCamera + DrawOffset(particle), CellSource(particle.Cell), tint,
                    particle.Rotation, origin, scale, SpriteEffects.None, depth);
                drawn++;
            }
            return drawn;
        }

        internal int Draw(SpriteBatch spriteBatch, bool emissive, float systemPresence,
                          Vector2 screenOffsetPixels, float pixelScale, WorldLight worldLight,
                          SurfaceWave wave = default)
        {
            if (_atlas == null || systemPresence <= 0f || _liveCount == 0)
                return 0;
            var viewportTopLeft = new Vector2(Game1.viewport.X, Game1.viewport.Y);
            float viewportWidth = Game1.viewport.Width, viewportHeight = Game1.viewport.Height;
            var origin = new Vector2(AtlasCellSizePixels * 0.5f);
            int drawn = 0;
            for (int i = 0; i < _liveCount; i++)
            {
                ref Particle particle = ref _pool[i];
                if (particle.Emissive != emissive || particle.Ground || particle.Cell == AtlasCell.GameLeaf)
                    continue;
                float alpha = Presence(particle) * systemPresence;
                if (alpha <= 0.004f)
                    continue;
                Vector2 fromCamera = particle.WorldPosition + DrawOffset(particle) - viewportTopLeft;
                float margin = particle.SizePixels;
                if (fromCamera.X < -margin || fromCamera.X > viewportWidth + margin
                    || fromCamera.Y < -margin || fromCamera.Y > viewportHeight + margin)
                    continue;
                // The tint carries the alpha in all four channels because the atlas is
                // premultiplied: fading a premultiplied sprite means fading its colour, not only
                // the channel a straight-alpha sprite would use.
                Color tint = worldLight.Apply(particle.Tint, alpha, Vector3.One);
                float scale = particle.SizePixels / AtlasCellSizePixels * pixelScale;
                Vector2 screenPosition = (fromCamera + screenOffsetPixels) * pixelScale;
                // Only the flat things bend. A spark is a point of light and a mote is dust:
                // neither has a face for a wave to run along, and bending them reads as a fault.
                bool flat = particle.Cell is AtlasCell.Petal or AtlasCell.Leaf;
                if (wave.Bends && flat)
                {
                    DrawBentByTheSurface(spriteBatch, ref particle, screenPosition, scale, tint, wave, pixelScale);
                    drawn++;
                    continue;
                }
                spriteBatch.Draw(_atlas, screenPosition,
                    CellSource(particle.Cell), tint, particle.Rotation, origin, scale,
                    SpriteEffects.None, 0f);
                drawn++;
            }
            return drawn;
        }

        /// <summary>One leaf, drawn in bands so the surface wave can run along it the way it runs
        /// along everything else the water covers.
        ///
        /// <para>
        /// Each band is sampled at its OWN place in the world, so the field bends the leaf across
        /// its length instead of shifting it as a block, and the band's origin is written relative
        /// to the whole cell so every band still turns about the leaf's centre. The band's world
        /// position is carried around the rotation as well: a leaf lying on its side is bent along
        /// the direction it is actually pointing.
        /// </para></summary>
        private void DrawBentByTheSurface(SpriteBatch spriteBatch, ref Particle particle,
                                          Vector2 screenPosition, float scale, Color tint,
                                          in SurfaceWave wave, float pixelScale)
        {
            Rectangle cell = CellSource(particle.Cell);
            int bandRows = AtlasCellSizePixels / SurfaceWaveBands;
            float half = AtlasCellSizePixels * 0.5f;
            float worldPerCellPixel = particle.SizePixels / AtlasCellSizePixels;
            float turnSin = (float)Math.Sin(particle.Rotation), turnCos = (float)Math.Cos(particle.Rotation);
            for (int band = 0; band < SurfaceWaveBands; band++)
            {
                int top = band * bandRows;
                var source = new Rectangle(cell.X, cell.Y + top, cell.Width, bandRows);
                // Origin measured from the BAND's own top-left but pointing at the whole leaf's
                // centre, which is what keeps every band turning about one point.
                var origin = new Vector2(half, half - top);
                // Where this band sits in the world, along the leaf and turned with it.
                float alongLeaf = (top + bandRows * 0.5f - half) * worldPerCellPixel;
                var bandWorld = particle.WorldPosition + new Vector2(-turnSin * alongLeaf, turnCos * alongLeaf);
                Vector2 push = wave.OffsetAt(bandWorld) * pixelScale;
                spriteBatch.Draw(_atlas, screenPosition + push, source, tint,
                    particle.Rotation, origin, scale, SpriteEffects.None, 0f);
            }
        }

        /// <summary>
        /// The leaves drawn from the game's own art, in a batch the caller opens with point
        /// sampling (the game's art is pixel art, and the pool's own pass samples linearly).
        /// </summary>
        internal int DrawGameArt(SpriteBatch spriteBatch, float systemPresence, Vector2 screenOffsetPixels,
                                 float pixelScale, WorldLight worldLight)
        {
            if (systemPresence <= 0f || _liveCount == 0 || Game1.mouseCursors == null)
                return 0;
            var viewportTopLeft = new Vector2(Game1.viewport.X, Game1.viewport.Y);
            float viewportWidth = Game1.viewport.Width, viewportHeight = Game1.viewport.Height;
            var origin = new Vector2(8f, 8f);
            int drawn = 0;
            for (int i = 0; i < _liveCount; i++)
            {
                ref Particle particle = ref _pool[i];
                if (particle.Cell != AtlasCell.GameLeaf || particle.Ground)
                    continue;
                float alpha = Presence(particle) * systemPresence;
                if (alpha <= 0.004f)
                    continue;
                Vector2 fromCamera = particle.WorldPosition + DrawOffset(particle) - viewportTopLeft;
                float margin = particle.SizePixels;
                if (fromCamera.X < -margin || fromCamera.X > viewportWidth + margin
                    || fromCamera.Y < -margin || fromCamera.Y > viewportHeight + margin)
                    continue;
                Color tint = worldLight.Apply(particle.Tint, alpha, GameLeafArtColour(particle.ArtRow));
                // The game's own turning-over: ten frames a tenth of a second each, there and back.
                int step = (int)((particle.AgeSeconds + particle.ArtClockOffset) * 10f) % 18;
                int frame = step < 10 ? step : 18 - step;
                var source = new Rectangle(352 + frame * 16, particle.ArtRow, 16, 16);
                spriteBatch.Draw(Game1.mouseCursors, (fromCamera + screenOffsetPixels) * pixelScale, source, tint,
                    0f, origin, particle.SizePixels / 16f * pixelScale, SpriteEffects.None, 0f);
                drawn++;
            }
            return drawn;
        }

        internal void ForgetRefusals() => SpawnsRefused = 0;

        private static Rectangle CellSource(AtlasCell cell)
            => new((int)cell * AtlasCellSizePixels, 0, AtlasCellSizePixels, AtlasCellSizePixels);

        /// <summary>
        /// Draw one atlas cell directly, outside the pool: for the things that are one per place
        /// rather than many per second (a rainbow over a fall). Must be called between the same
        /// Begin and End the pool's group is drawn in, so it shares its blend and its scale.
        /// </summary>
        /// <param name="sizePixels">Width and height on screen, already in screen pixels.</param>
        /// <param name="originFraction">Where in the cell the position points: (0.5, 1) is the
        /// bottom centre.</param>
        internal void DrawCell(SpriteBatch spriteBatch, AtlasCell cell, Vector2 screenPosition, Vector2 sizePixels,
                               Color tint, Vector2 originFraction)
        {
            if (_atlas == null)
                return;
            spriteBatch.Draw(_atlas, screenPosition, CellSource(cell), tint, 0f,
                originFraction * AtlasCellSizePixels, sizePixels / AtlasCellSizePixels, SpriteEffects.None, 0f);
        }

        /// <summary>How much of a particle is showing: up over the first slice of its life, down
        /// over the last. Both ends, always, so nothing appears or vanishes on a frame boundary.</summary>
        private static float Presence(in Particle particle)
        {
            float share = MathHelper.Clamp(particle.AgeSeconds / particle.LifetimeSeconds, 0f, 1f);
            float rising = MathHelper.Clamp(share / FadeInShare, 0f, 1f);
            float falling = MathHelper.Clamp((1f - share) / FadeOutShare, 0f, 1f);
            return Math.Min(rising, falling);
        }

        // ---- the atlas ----

        /// <summary>
        /// Build the shapes on the processor at load, in white, premultiplied.
        ///
        /// <para>White because every particle is tinted at draw time, and one white shape tinted
        /// five ways is one texture and one batch, where five coloured shapes would be five of
        /// each. The mod already builds its noise and contact-blob textures this way, so nothing
        /// ships as a file that a content pack could half-replace.</para>
        /// </summary>
        private static Texture2D BuildAtlas(GraphicsDevice device)
        {
            int width = AtlasCellCount * AtlasCellSizePixels;
            var pixels = new Color[width * AtlasCellSizePixels];
            for (int cell = 0; cell < AtlasCellCount; cell++)
            {
                for (int y = 0; y < AtlasCellSizePixels; y++)
                {
                    for (int x = 0; x < AtlasCellSizePixels; x++)
                    {
                        // Cell coordinates from -1 to 1, so every shape below is written in the
                        // same space whatever the cell size ends up being.
                        float across = (x + 0.5f) / AtlasCellSizePixels * 2f - 1f;
                        float down = (y + 0.5f) / AtlasCellSizePixels * 2f - 1f;
                        if ((AtlasCell)cell == AtlasCell.Rainbow)
                        {
                            pixels[y * width + cell * AtlasCellSizePixels + x] = RainbowPixel(across, down);
                            continue;
                        }
                        float alpha = (AtlasCell)cell switch
                        {
                            AtlasCell.SoftGlow => SoftGlowAlpha(across, down),
                            AtlasCell.Spark => SparkAlpha(across, down),
                            AtlasCell.Mote => MoteAlpha(across, down),
                            AtlasCell.Petal => PetalAlpha(across, down),
                            AtlasCell.Tumbleweed => TumbleweedAlpha(across, down),
                            _ => LeafAlpha(across, down),
                        };
                        byte level = (byte)MathHelper.Clamp(alpha * 255f, 0f, 255f);
                        pixels[y * width + cell * AtlasCellSizePixels + x] = new Color(level, level, level, level);
                    }
                }
            }
            var texture = new Texture2D(device, width, AtlasCellSizePixels, false, SurfaceFormat.Color);
            texture.SetData(pixels);
            return texture;
        }

        /// <summary>
        /// A rainbow: a band of hue standing on the bottom edge of the cell as a half ring, red at
        /// the outside and violet at the inside, the way water bends sunlight. Soft at both rims,
        /// and fading out toward its feet, because a rainbow in spray stands in the spray and has
        /// no feet on the rock. Premultiplied, like every cell, so the pool's additive blend and a
        /// plain white tint draw it as it is.
        /// </summary>
        private static float TumbleweedAlpha(float across, float down)
        {
            float radius = (float)Math.Sqrt(across * across + down * down);
            if (radius > 0.94f)
                return 0f;
            float angle = (float)Math.Atan2(down, across);
            float twigs = 0f;
            // Curved stems at several depths in the ball, each broken in places, so it reads as a
            // tangle rather than as rings.
            for (int stem = 0; stem < 9; stem++)
            {
                float phase = stem * 1.7f;
                float ring = 0.16f + 0.088f * stem + 0.06f * (float)Math.Sin(angle * 3f + phase);
                float onStem = 1f - MathHelper.Clamp(Math.Abs(radius - ring) / 0.075f, 0f, 1f);
                bool broken = Math.Sin(angle * 2f + phase * 2.3f) < -0.55f;
                if (!broken)
                    twigs = Math.Max(twigs, onStem);
            }
            // A few stalks across the middle, the way a dry bush grows from one root.
            for (int stalk = 0; stalk < 5; stalk++)
            {
                float turn = stalk * 1.05f + 0.3f;
                float distance = Math.Abs(across * (float)Math.Sin(turn) - down * (float)Math.Cos(turn));
                float onStalk = 1f - MathHelper.Clamp(distance / 0.065f, 0f, 1f);
                twigs = Math.Max(twigs, onStalk * (radius < 0.86f ? 1f : 0f));
            }
            float edge = 1f - MathHelper.Clamp((radius - 0.86f) / 0.08f, 0f, 1f);
            return MathHelper.Clamp(twigs, 0f, 1f) * edge;
        }

        private static Color RainbowPixel(float across, float down)
        {
            const float outer = 0.98f, inner = 0.60f;
            // Rise is halved so the arc fills the whole cell: drawn twice as wide as it is tall
            // (the caller's proportion) that makes a true semicircle standing on the bottom edge.
            // With rise unhalved the arc sat in the bottom half of the cell and reached the
            // screen as a flat band at the water's edge (the author asked why it was so low).
            float rise = (1f - down) * 0.5f;                // 0 at the bottom edge, 1 at the top
            float radius = (float)Math.Sqrt(across * across + rise * rise);
            float band = (radius - inner) / (outer - inner);
            if (band <= 0f || band >= 1f || rise <= 0f)
                return Color.Transparent;
            float rims = SoftEdge(0f, 0.16f, band) * SoftEdge(1f, 0.84f, band);
            float standing = rise / Math.Max(radius, 0.001f);   // 1 at the crown, 0 at the feet
            float alpha = rims * SoftEdge(0f, 0.45f, standing) * 0.55f;
            if (alpha <= 0.002f)
                return Color.Transparent;
            // Hue from red (outside) to violet (inside), 270 degrees of the wheel.
            float hue = (1f - band) * 270f;
            Vector3 colour = HueToRgb(hue);
            return new Color(colour.X * alpha, colour.Y * alpha, colour.Z * alpha, alpha);
        }

        private static Vector3 HueToRgb(float hueDegrees)
        {
            float h = hueDegrees / 60f;
            float x = 1f - Math.Abs(h % 2f - 1f);
            return (int)h switch
            {
                0 => new Vector3(1f, x, 0f),
                1 => new Vector3(x, 1f, 0f),
                2 => new Vector3(0f, 1f, x),
                3 => new Vector3(0f, x, 1f),
                4 => new Vector3(x, 0f, 1f),
                _ => new Vector3(1f, 0f, x),
            };
        }

        private static float SoftGlowAlpha(float across, float down)
        {
            float radius = (float)Math.Sqrt(across * across + down * down);
            float falloff = Math.Max(0f, 1f - radius);
            // Squared for the body, with a third term that keeps a bright middle. A plain square
            // falloff reads as a smudge; a plain disc reads as a dot with a ring around it.
            return falloff * falloff * (0.35f + 0.65f * falloff);
        }

        private static float SparkAlpha(float across, float down)
        {
            float radius = (float)Math.Sqrt(across * across + down * down) / 0.55f;
            float falloff = Math.Max(0f, 1f - radius);
            return falloff * falloff * falloff;
        }

        private static float MoteAlpha(float across, float down)
        {
            // The lit part is most of the cell, not a third of it. It was 0.38 and the sprite
            // that reached the screen was a quarter of the size it was asked for, which reads as
            // "the dust is too small" and is really the art being mostly empty.
            float radius = (float)Math.Sqrt(across * across + down * down) / 0.62f;
            float falloff = Math.Max(0f, 1f - radius);
            return falloff * falloff * (0.45f + 0.55f * falloff);
        }

        private static float PetalAlpha(float across, float down)
        {
            // A blossom petal seen flat. The shape this replaced tapered straight from a wide end
            // to a point, which is the definition of a triangle, and read as one on screen.
            // Four things separate a petal from that: the sides swell out of a narrow neck
            // instead of running straight down to it, the far end is a blunt round rather than a
            // corner, that round is cleft the way a real sakura petal is, and the whole thing
            // leans, because a petal that is perfectly symmetrical reads as a symbol of a petal.
            float alongPetal = (1f - down) * 0.5f;      // 0 at the neck, 1 at the tip
            if (alongPetal <= 0f) return 0f;
            // The lean is a sideways shift that grows with the square of the distance from the
            // neck, so the petal curves rather than shearing.
            float leanAcross = across - PetalLean * alongPetal * alongPetal;
            // A low power swells the sides out early: at a tenth of the way up the petal is
            // already a third as wide as it will get, so the neck is a neck and not a spike.
            float halfWidth = PetalHalfWidth * (float)Math.Pow(alongPetal, 0.55);
            if (alongPetal > PetalCapStart)
            {
                // The last quarter rounds off. A superellipse rather than a circle, because a
                // circular cap starts narrowing immediately and takes the width with it; this
                // holds the petal wide and then closes over the final tenth.
                float intoCap = (alongPetal - PetalCapStart) / (1f - PetalCapStart);
                halfWidth *= (float)Math.Pow(Math.Max(0f, 1f - Math.Pow(intoCap, 2.0)), 0.42);
            }
            if (halfWidth <= 0.001f) return 0f;
            float body = SoftEdge(1f, 0.62f, Math.Abs(leanAcross) / halfWidth);
            // The cleft, and only in the top of the petal: a soft V, not a slot cut through it.
            float intoNotch = MathHelper.Clamp((alongPetal - PetalNotchStart) / (1f - PetalNotchStart), 0f, 1f);
            if (intoNotch > 0f)
            {
                float notchHalfWidth = 0.42f * halfWidth * intoNotch;
                if (notchHalfWidth > 0.002f)
                    body *= SoftEdge(0f, notchHalfWidth, Math.Abs(leanAcross));
            }
            return body;
        }

        /// <summary>Half the petal at its widest, in cell coordinates that run -1 to 1.</summary>
        private const float PetalHalfWidth = 0.82f;
        /// <summary>How far the tip leans off the neck's centre line. Small on purpose: enough
        /// that no two rotations of the sprite look like the same shape mirrored.</summary>
        private const float PetalLean = 0.18f;
        /// <summary>Where the blunt end starts rounding off, measured from the neck.</summary>
        private const float PetalCapStart = 0.55f;
        /// <summary>Where the cleft in the blunt end begins. It has to sit inside the cap, or the
        /// petal reads as two petals stuck together at the neck.</summary>
        private const float PetalNotchStart = 0.84f;

        private static float LeafAlpha(float across, float down)
        {
            // Pointed at both ends, which is what separates a leaf from a petal at this size.
            float halfWidth = 0.46f * (1f - down * down);
            if (halfWidth <= 0.001f) return 0f;
            float sideways = Math.Abs(across) / halfWidth;
            return SoftEdge(1f, 0.70f, sideways);
        }

        /// <summary>Smooth 0-to-1 ramp between two edges, in either direction. The one place these
        /// shapes get their softness from, so an edge is never a staircase at 32 pixels.</summary>
        private static float SoftEdge(float zeroAt, float oneAt, float value)
        {
            float span = oneAt - zeroAt;
            if (Math.Abs(span) < 0.0001f) return value == zeroAt ? 0f : 1f;
            float t = MathHelper.Clamp((value - zeroAt) / span, 0f, 1f);
            return t * t * (3f - 2f * t);
        }

        public void Dispose()
        {
            _atlas?.Dispose();
            _atlas = null;
            _liveCount = 0;
        }
    }
}
