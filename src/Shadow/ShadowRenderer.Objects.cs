using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Buildings;
using StardewValley.Characters;
using StardewValley.Objects;
using StardewValley.TerrainFeatures;
using SObject = StardewValley.Object;

namespace SDVRadiance
{
    /// <summary>
    /// ShadowRenderer — OBJECT shadows: one silhouette per tree/bush/crop/clump/furniture/
    /// craftable/critter, each of which the game hands us as an entity we can ask for its sprite.
    /// EmitObject routes every one of them through the shared bake cache.
    /// Props painted into the map instead of placed as entities live in ShadowRenderer.TileProps.cs.
    /// </summary>
    internal sealed partial class ShadowRenderer
    {
        /// <summary>A pixel of art at the root, in screen pixels: what is tucked under the base on top of the blur.</summary>
        private const float RootTuckArtPixels = 4f;

        /// <summary>
        /// How far a shadow's root slides up under its caster when the shadow falls toward the viewer.
        /// </summary>
        /// <remarks>
        /// The baked silhouette is blurred both ways from its edge, so at the feet it starts at half
        /// strength and fades to nothing over the blur radius. With the sun beyond the bottom of the
        /// screen (the default) the shadow runs up the screen and that fading root lies behind the
        /// trunk, where the art covers it. Turn the sun round toward the top (Sun direction 180) and
        /// the shadow comes forward: the faded root is in front of the base, and the shadow reads as a
        /// separate patch a little way below a tree or a fence post instead of growing out of it
        /// (reported with a picture by szyoda on Nexus). Sliding the root up by the blur, plus a pixel
        /// of art, puts the faded part under the base, which is drawn over it, so what shows starts at
        /// full strength where the wood meets the ground. Scaled by how much the shadow points toward
        /// the viewer: nothing at all for a shadow running up the screen, so the default look is
        /// untouched.
        /// </remarks>
        private static Vector2 RootTuckUnderBase(ShadowProjection projection, float blur)
        {
            float alongLength = (float)Math.Sqrt(projection.AlongX * projection.AlongX + projection.AlongY * projection.AlongY);
            if (alongLength <= 0.0001f || projection.AlongY <= 0f)
                return Vector2.Zero;
            float towardViewer = projection.AlongY / alongLength;
            return new Vector2(0f, -towardViewer * (Math.Max(0f, blur) + RootTuckArtPixels));
        }

        /// <summary>
        /// One entry point for object shadows: during the BAKE pass (RenderingWorld) it renders the
        /// sprite+gradient to a pooled RT keyed by the SPRITE (texture+src+flip — every identical
        /// crop/tree/bush shares one bake); during the COMPOSITE pass it draws that baked RT leaning
        /// by the sun (smooth, no bands). Falls back to <see cref="DrawBandedGradient"/> only when
        /// the sprite is too big for a slot or wasn't baked.
        /// </summary>
        /// <param name="groundAnchorWorldY">The caster's own contact row in world pixels, for a
        /// caller that has one. Only buildings do. Everything else on this path is grounded from
        /// <paramref name="depth"/> instead (see <see cref="ShadowPieceDepthUnder"/>), which keeps
        /// the per-column tie-break that depth carries and that a world Y could not hold. Either
        /// way the shadow is cut along its length and each piece sorted at the depth of the floor
        /// row it lies on, rather than all of it at the caster's own row.</param>
        /// <param name="groundForeshortening">The ground's slant to lay a solid's width down by,
        /// for a caller whose casters have a slant of their own: people do (see
        /// <see cref="ModConfig.ShadowCharacterGroundForeshortening"/>). Null takes the objects'.</param>
        /// <param name="spriteRotation">How far the game is turning this sprite about its feet
        /// right now, in SpriteBatch's sense: a shaken tree. Composed into the lay-down, so the
        /// shadow sways with the tree and re-bakes while it does; zero for everything that stands still.</param>
        /// <summary>The lay-down for these inputs, worked out once and handed back while they repeat:
        /// every grass tuft and crop of a frame shares the sun, so all but the first of a run of
        /// them would have taken the same two sines and cosines again.</summary>
        private ShadowProjection ProjectionFor(ShadowGeometry geometry, float rotation, float stretch, float foreshortening, float spriteRotation)
        {
            if (_lastProjectionValid && geometry == _lastProjectionGeometry && rotation == _lastProjectionRotation
                && stretch == _lastProjectionStretch && foreshortening == _lastProjectionForeshortening && spriteRotation == _lastProjectionSpriteRotation)
                return _lastProjection;
            _lastProjection = (geometry == ShadowGeometry.Card
                ? ShadowProjection.ForCard(rotation, stretch)
                : ShadowProjection.ForSolid(rotation, stretch, foreshortening))
                .Rotated(spriteRotation);
            _lastProjectionGeometry = geometry;
            _lastProjectionRotation = rotation;
            _lastProjectionStretch = stretch;
            _lastProjectionForeshortening = foreshortening;
            _lastProjectionSpriteRotation = spriteRotation;
            _lastProjectionValid = true;
            return _lastProjection;
        }
        private ShadowProjection _lastProjection;
        private bool _lastProjectionValid;
        private ShadowGeometry _lastProjectionGeometry;
        private float _lastProjectionRotation, _lastProjectionStretch, _lastProjectionForeshortening, _lastProjectionSpriteRotation;

        private void EmitObject(SpriteBatch spriteBatch, Texture2D texture, Rectangle sourceRect, Vector2 feet,
            Vector2 baseOrigin, float alpha, float rotation, float stretch, float depth, float blur,
            float headFade = HeadFade, SpriteEffects effects = SpriteEffects.None,
            ShadowGeometry geometry = ShadowGeometry.Solid, float? groundAnchorWorldY = null,
            Color? shadowColor = null, bool contactPool = true, float fadeShareFromFeet = 1f,
            float? groundForeshortening = null, float spriteRotation = 0f, float groundedBodyWidth = 0f, float casterScale = 1f,
            float drawSway = 0f)
        {
            // A shaken caster bakes under a key of its own. Trees of one kind share one bake, and
            // the shake is one tree's: baked into the shared entry, the shaken lean was asked back
            // by every still twin on the next frame, so every tree of that kind on screen swayed
            // with the one being chopped or flicked between the two leans frame by frame.
            var key = (texture, sourceRect, spriteRotation != 0f ? effects | ShakenMarker : effects);
            // The lean is baked into the pixels as the projection that lays this caster down: a
            // card keeps its width level on the screen (the shear this always was, and what a
            // fence's shadow is), a solid lays its width across the sun's direction on the ground,
            // foreshortened the way the ground is. The tip of a column of any height lands in the
            // same place under both, so the two never disagree about where the sun is. See
            // ShadowProjection for the geometry and why a solid's width has to lie down.
            ShadowProjection projection = ProjectionFor(geometry, rotation, stretch, groundForeshortening ?? _groundForeshortening, spriteRotation);
            if (_isBakingObjects)
            {
                // A whole-map walk stops baking at the cap: past it every bake would only evict
                // one the screen may be using, and the lazy path handles the rest as before.
                if (_bakeWholeMap && _bakedObjectCache.Count >= ObjectBakeCapTotal)
                    return;
                if (_objectGraphicsDevice != null && !_bakedObjectCache.ContainsKey(key)
                    && BakeObjectSprite(_objectGraphicsDevice, texture, sourceRect, baseOrigin, effects, projection, blur, out RenderTarget2D renderTarget, out Vector2 feetInRenderTarget, fadeShareFromFeet: fadeShareFromFeet))
                {
                    _bakedObjectCache[key] = NewObjectBake(_objectGraphicsDevice, renderTarget, feetInRenderTarget, projection, blur);
                    _bakedObjectCache[key].BakedFadeShare = fadeShareFromFeet;
                }
                return;
            }
            // The contact pool stays on the real feet; only the cast shadow tucks under the base.
            Vector2 contactFeet = feet;
            feet += RootTuckUnderBase(projection, blur);
            if (_bakedObjectCache.TryGetValue(key, out SpriteBake? bakedEntry))
            {
                // Asked once a tick per bake: a meadow is nine hundred tufts drawn from a handful of
                // bakes, and the answer for the second tuft of a kind is the first one's.
                bool driftCheckedThisTick = bakedEntry.LastUsedTick == SharedTicks.Now;
                bakedEntry.LastUsedTick = SharedTicks.Now;
                // The lean is in the PIXELS, so the sun walking across the sky makes every bake
                // gradually wrong. That used to be answered by throwing the whole cache away
                // whenever a rounded sun angle changed, which on a continuous clock happens about
                // twice a second: a hundred-sprite screen re-baked a hundred times a second, in
                // bursts, all day. Now each sprite is judged on its own error: how far its
                // farthest pixel has moved between the projection in the pixels and the one the
                // sun asks for now, in screen pixels. A tall tree earns a re-bake every second or
                // so and a small crop goes minutes without one, which is both correct and an order
                // of magnitude less work than the old sweep.
                if (!driftCheckedThisTick && (projection.Drift(bakedEntry.BakedProjection, sourceRect.Width, sourceRect.Height) * 4f > ShearRefreshPixels
                        || Math.Abs(blur - bakedEntry.BakedBlur) > 0.3f
                        || bakedEntry.BakedContactHardness != ContactHardnessNow || bakedEntry.BakedDepth != BakeDepthNow
                        || bakedEntry.BakedPenumbraStretch != PenumbraStretchNow
                        || Math.Abs(bakedEntry.BakedFadeShare - fadeShareFromFeet) > 0.02f)
                    && _objectBakeQueue.Count < ObjectBakeQueueCap)
                    _objectBakeQueue[key] = new ObjectBakeRequest { BaseOrigin = baseOrigin, Projection = projection, Blur = blur, FadeShareFromFeet = fadeShareFromFeet };
                FrameCost.Count(FrameCost.Counter.ShadowSprites);
                // ONE draw of ONLY the content: the soft edge is in the baked pixels (see
                // SpriteBake.BakedBlur) and the source rect stops the card blending the slot's
                // acres of transparent padding (see ContentBounds). Origin re-anchors because a
                // source rect makes the draw's coordinates content-relative.
                Rectangle content = bakedEntry.Content.IsEmpty ? new Rectangle(0, 0, bakedEntry.Rt.Width, bakedEntry.Rt.Height) : bakedEntry.Content;
                // One slot texel is BakedScale screen pixels of silhouette, so the draw undoes the
                // bake's scale. Everything that fits a slot bakes at 4 and this is 1, exactly as
                // before; only the sprites that used to draw as bands come back magnified.
                // A caster drawn smaller than the game's 4 (a Junimo) is the same bake drawn smaller.
                float unbake = 4f / bakedEntry.BakedScale * casterScale;
                Vector2 bakedOrigin = bakedEntry.FeetInRt - new Vector2(content.X, content.Y);
                // The bake already holds a black, soft-edged silhouette, so it is tinted WHITE to
                // come out as itself. A mask caller wants the same pixels read as coverage, which
                // is the same white: the two agree, and only the banded fallback has to be told.
                // Cut along its length and sorted per floor row either way. A caster that knows
                // its own contact row hands that over; everything else on this path hands over the
                // sort depth it already built, which carries the same answer plus its tie-break.
                // The lean is in the pixels, so the grounded draw is told which way they run: it
                // walks the wall test along the shadow and lands the building rule where the
                // shadow's axis crosses each row, rather than straight up from the feet.
                if (groundAnchorWorldY is float bakedAnchor)
                    DrawSoftGrounded(spriteBatch, Taps9, bakedEntry.Rt, content, feet, shadowColor ?? ShadowInk, alpha, drawSway,
                        bakedOrigin, new Vector2(unbake, unbake), bakedAnchor, SpriteEffects.None, 0f, laidDownLean: rotation);
                else
                    DrawSoftGrounded(spriteBatch, Taps9, bakedEntry.Rt, content, feet, shadowColor ?? ShadowInk, alpha, drawSway,
                        bakedOrigin, new Vector2(unbake, unbake), depth, SpriteEffects.None, 0f,
                        anchorIsSortDepth: true);
            }
            else
            {
                // A sprite too big for the largest slot can never be baked, so asking for it is a
                // request that fails every frame for the rest of the session. Forest reported
                // twenty bake misses per frame, dead flat - not twenty this frame and eleven the
                // next, the SAME twenty forever - with the cache at 65 of 464 slots and no
                // evictions. That is not a cache under pressure, which is what a miss count is
                // there to catch; it is the same handful of sprites being queued, attempted,
                // refused and redrawn as bands, over and over.
                //
                // The fit test is a pure function of the sprite and the sun, so it can be asked
                // here for nothing instead of being discovered inside a bake that then throws its
                // work away. It also un-asks itself: the need grows with the lean, so a sprite too
                // big at a low sun fits again as the sun rises, with no state to go stale.
                bool tooBig = !ObjectBakeCouldFit(sourceRect, baseOrigin, projection, blur);
                // Named here, once each. The refusal used to be logged inside the bake, which the
                // pre-check now means these sprites never reach: the counter would say twenty and
                // nothing anywhere would say WHICH twenty.
                if (tooBig)
                    NoteOversize(sourceRect, baseOrigin, projection);
                if (!tooBig && _objectBakeQueue.Count < ObjectBakeQueueCap)
                    _objectBakeQueue[key] = new ObjectBakeRequest { BaseOrigin = baseOrigin, Projection = projection, Blur = blur, FadeShareFromFeet = fadeShareFromFeet };
                // Counted here rather than at the queue insert: the queue is a dictionary keyed by
                // sprite, so two misses of the SAME sprite in one frame collapse into one entry and
                // the count would under-report exactly the case it exists to catch. A miss is a
                // drawing that came out as bands instead of a silhouette, and every one of them is
                // worth knowing about.
                //
                // Counted apart from the misses, because they need opposite readings. A miss says
                // wait, the picture is about to improve; this says it is not going to, and the two
                // were indistinguishable in the report while one of them was almost all of it.
                FrameCost.Count(tooBig ? FrameCost.Counter.BakeTooBig : FrameCost.Counter.BakeMisses);
                FrameCost.Count(FrameCost.Counter.ShadowSprites);
                // The bands are grounded here too, and by the same two routes: a world row when
                // the caller knows one, otherwise the sort depth it computed, offset per band.
                // A character's bands take the grounded look (a horse at a low sun is too long for a
                // slot and lands here all morning); an object's are turned as they always were.
                if (groundedBodyWidth > 0f)
                    DrawBandedGrounded(spriteBatch, texture, sourceRect, feet, baseOrigin, alpha, rotation + spriteRotation,
                        stretch, groundAnchorWorldY, depth, blur, headFade, effects, shadowColor, groundedBodyWidth, casterScale);
                else
                    DrawBandedGradient(spriteBatch, texture, sourceRect, feet, baseOrigin, alpha, rotation + spriteRotation,
                        new Vector2(4f * casterScale, 4f * stretch * casterScale), groundAnchorWorldY ?? depth, blur, headFade, effects,
                        anchorIsSortDepth: !groundAnchorWorldY.HasValue, shadowColor: shadowColor,
                        shadowLengthPerHeight: stretch);
            }
            if (contactPool)
                DrawContactPoolUnder(spriteBatch, sourceRect, contactFeet, alpha, depth, blur);
        }

        /// <summary>A character's bands, taking the grounded look. Kept out of EmitObject because the
        /// lambda captures EmitObject's own parameters, and C# builds the object holding them when
        /// the method is entered, whether the branch runs or not: 14 MB a second on a farm, one
        /// for every shadow drawn, measured with dotnet-trace on 25/9.</summary>
        private void DrawBandedGrounded(SpriteBatch spriteBatch, Texture2D texture, Rectangle sourceRect, Vector2 feet,
            Vector2 baseOrigin, float alpha, float rotation, float stretch, float? groundAnchorWorldY, float depth, float blur,
            float headFade, SpriteEffects effects, Color? shadowColor, float groundedBodyWidth, float casterScale)
            => WithGroundedCast(() => DrawBandedGradient(spriteBatch, texture, sourceRect, feet, baseOrigin, alpha, rotation,
                new Vector2(4f * casterScale, 4f * stretch * casterScale), groundAnchorWorldY ?? depth, blur, headFade, effects,
                anchorIsSortDepth: !groundAnchorWorldY.HasValue, shadowColor: shadowColor,
                shadowLengthPerHeight: stretch), groundedBodyWidth);

        /// <summary>The contact pool under a daylight caster (ModConfig.ContactShadowStrength): the
        /// (grass blades and crops are ground cover and ask for none, or a whole field reads as mud)
        /// same soft ellipse the seated characters and the farm buildings already stand in, sized
        /// from the art's width and capped at a tile, because a tree's crown is not its footprint.
        /// Drawn at the caster's own sort depth and with the pass's own alpha, so it sits under the
        /// thing and fades with the daylight shadows rather than switching off at dusk.</summary>
        private void DrawContactPoolUnder(SpriteBatch spriteBatch, Rectangle sourceRect, Vector2 feet, float alpha, float depth, float blur)
        {
            float strength = _contactPoolStrength;
            if (strength <= 0.001f || alpha <= 0.01f)
                return;
            float halfWidth = MathHelper.Clamp(sourceRect.Width * 4f * 0.45f, 8f, 32f);
            DrawContactBlob(spriteBatch, feet, halfWidth, halfWidth * 0.4f, alpha * strength, depth, blur);
        }
        /// <summary>The dial, read once per frame with the other kind tuning (CaptureKindTuning).</summary>
        private float _contactPoolStrength;

        /// <summary>The grounding pool under a person or an animal
        /// (ModConfig.ContactShadowPeopleStrength): the same soft ellipse the objects' pool is,
        /// at the caster's own row and with the pass's own alpha, so it fades with the daylight
        /// shadows at dusk. At midday the cast itself is short and runs up the screen behind the
        /// body, where the sprite covers it, and this is what says the person is standing on the
        /// ground at all.</summary>
        private void DrawPeoplePoolUnder(SpriteBatch spriteBatch, Vector2 feet, float halfWidth, float alpha, float depth, float blur)
        {
            float strength = _contactPoolPeopleStrength;
            if (strength <= 0.001f || alpha <= 0.01f)
                return;
            // The feet every cast pivots on are lifted ten pixels up into the sprite (FeetLift),
            // which is right for a silhouette's pivot and wrong for a pool: centred there, all
            // but a four-pixel sliver of it sat behind the boots, measured on the farm at noon
            // with the dial at 1. The pool sits at the sprite's true bottom, so half of it shows
            // under the boots the way half of an object's shows under its foot row.
            DrawContactBlob(spriteBatch, feet + new Vector2(0f, FeetLift), halfWidth, halfWidth * 0.5f, alpha * strength, depth, blur);
        }
        private float _contactPoolPeopleStrength;

        /// <summary>How far the baked lean may drift from the true one, at the sprite's tip, before
        /// it is worth a re-bake. Under a pixel and a half nothing is visible; the whole point is
        /// that this is measured per sprite instead of assumed for all of them.</summary>
        private const float ShearRefreshPixels = 1.5f;
        /// <summary>Sprites the bake pass will be asked for in one frame. Misses and stale leans
        /// share it; misses are served first because a miss is a visibly different drawing.</summary>
        private const int ObjectBakeQueueCap = 128;
        /// <summary>Stale leans re-baked per frame. A screen full of trees crossing the threshold
        /// together must not turn into one long frame; a couple of frames of a lean that is two
        /// pixels off is not something anyone can see.</summary>
        private const int MaxShearRefreshesPerFrame = 12;

        /// <summary>Bake a sprite (black + feet→head gradient) to a pooled object RT, laid down by
        /// its projection about the feet point so the sun's lean is in the pixels.
        /// Returns false (→ banded fallback) only if it fits no slot at any bake scale.</summary>
        /// <param name="fadeShareFromFeet">How much of the WHOLE caster's height this piece is,
        /// measured from the feet, when the caster is cast in more than one piece. A tree is a
        /// trunk and a canopy; each used to get the full feet-to-tip fade over its own little
        /// height, so the ramp restarted in the middle and the trunk's shadow ended at a twentieth
        /// of its strength exactly where the canopy's began at full. That step is what reads as a
        /// shadow coming away from the thing casting it. Passing the share here takes this piece's
        /// slice of the one ramp instead. 1 is a caster cast whole, which is nearly all of them.</param>
        private bool BakeObjectSprite(GraphicsDevice graphicsDevice, Texture2D texture, Rectangle sourceRect, Vector2 baseOrigin,
            SpriteEffects effects, ShadowProjection projection, float blurPixels, out RenderTarget2D renderTarget, out Vector2 feetInRenderTarget,
            RenderTarget2D? into = null, float fadeShareFromFeet = 1f)
        {
            renderTarget = null!;
            feetInRenderTarget = default;
            if (texture == null || sourceRect.IsEmpty)
                return false;
            // The bake-time blur stamps the silhouette shifted by up to the blur radius in every
            // direction, so the fit test keeps that much slack or the soft edge clips at the slot.
            // A refresh re-renders the slot the entry already owns and must keep its size; a first
            // bake takes the smallest class the silhouette fits, which is what stops a crop from
            // being handed a tree's slot.
            if (!ChooseBakeFit(sourceRect, baseOrigin, projection, blurPixels, into,
                               out int slotClass, out float scale, out float blurTexels, out float rimTexels,
                               out float left, out float right, out float top, out float bottom))
            {
                NoteOversize(sourceRect, baseOrigin, projection);
                return false;   // nothing fits, at any scale (a refresh: the lean grew past its own slot)
            }
            float spriteWidth = sourceRect.Width * scale, spriteHeight = sourceRect.Height * scale;
            _lastBakeClass = slotClass;
            _lastBakeScale = scale;
            renderTarget = into ?? ObjectBakeScratch(graphicsDevice, slotClass);
            // The feet go wherever the laid-down silhouette, blur and all, sits inside the slot. A
            // sideways shadow has as much to one side of its feet as the other, and a solid's near
            // edge dips below the feet row, so neither the slot's centre column nor its bottom row
            // can be assumed the way they were when only a shear was baked.
            feetInRenderTarget = new Vector2(
                (float)Math.Round(renderTarget.Width * 0.5f - (left + right) * 0.5f),
                (float)Math.Round(renderTarget.Height - bottom - rimTexels - 1f));
            var bakeScale = new Vector2(scale, scale);
            Vector2 pos = feetInRenderTarget - baseOrigin * bakeScale;  // so baseOrigin maps to the feet point
            Matrix lean = projection.About(feetInRenderTarget);
            try
            {
                graphicsDevice.SetRenderTarget(renderTarget);
                graphicsDevice.Clear(Color.Transparent);
                _renderTargetSpriteBatch!.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, SamplerState.PointClamp, null, RasterizerState.CullNone, null, lean);
                ScaleUpArt.Draw(_renderTargetSpriteBatch, texture, pos, sourceRect, Color.Black, 0f, Vector2.Zero, bakeScale, effects, 0f);
                _renderTargetSpriteBatch.End();
                WhitenBake(graphicsDevice, renderTarget.Bounds);
                // Continuous feet(full)→head(faint) gradient over the sprite's vertical extent,
                // laid down by the same projection so it follows the silhouette wherever that put
                // it. Drawn upright over the sprite it would fade the wrong rows now that rows no
                // longer stay where the sprite had them.
                _renderTargetSpriteBatch.Begin(SpriteSortMode.Deferred, MultiplyAlpha, SamplerState.PointClamp, null, RasterizerState.CullNone, null, lean);
                // The ramp runs head(top) to feet(bottom) down the gradient texture, so a piece
                // that is only the bottom share of its caster takes the bottom share of the ramp.
                int gradientRows = Math.Max(1, (int)Math.Round(_gradientTexture!.Height * MathHelper.Clamp(fadeShareFromFeet, 0.02f, 1f)));
                var gradientSlice = new Rectangle(0, _gradientTexture.Height - gradientRows, _gradientTexture.Width, gradientRows);
                _renderTargetSpriteBatch.Draw(_gradientTexture, pos, gradientSlice, Color.White, 0f, Vector2.Zero,
                    new Vector2(spriteWidth / _gradientTexture.Width, spriteHeight / gradientRows), SpriteEffects.None, 0f);
                _renderTargetSpriteBatch.End();
                // A source pixel one above the feet lands at (AlongX, AlongY) from them, so that is
                // both the direction the penumbra opens out along and, in its length, how far the
                // sun's disc is stretched along it. This slot is drawn THROUGH the projection, so
                // its pixels are screen pixels and the ellipse can be stamped straight into them,
                // and the shadow's own two extents are the sprite's sides carried through it. A rim
                // wider than a third of the extent it softens would eat the dark from both sides
                // at once, which is what makes a sideways shadow dissolve.
                float alongPerHeight = (float)Math.Sqrt(projection.AlongX * projection.AlongX + projection.AlongY * projection.AlongY);
                float acrossPerWidth = (float)Math.Sqrt(projection.AcrossX * projection.AcrossX + projection.AcrossY * projection.AcrossY);
                float rimRoot = (float)Math.Sqrt(PenumbraElongation(alongPerHeight));
                var objectRim = new Vector2(
                    PenumbraHeldToShadow(blurTexels / rimRoot, spriteWidth * acrossPerWidth),
                    PenumbraHeldToShadow(blurTexels * rimRoot, spriteHeight * alongPerHeight));
                BlurSlotInPlace(graphicsDevice, renderTarget, blurTexels, feetInRenderTarget,
                    new Vector2(projection.AlongX, projection.AlongY), alongPerHeight, objectRim);
                _lastBakeContent = ContentBounds(feetInRenderTarget, left, right, top, bottom, rimTexels, renderTarget.Width, renderTarget.Height);
                FrameCost.Count(FrameCost.Counter.ObjectBakes);
                return true;
            }
            catch
            {
                try { _renderTargetSpriteBatch!.End(); } catch { }
                // The target is the class's bake scratch, not a lease: nothing to hand back.
                if (into == null)
                    renderTarget = null!;
                return false;
            }
        }

        /// <summary>Bake exactly what the draw pass reported missing or stale — the warm-frame
        /// counterpart of the full enumeration. Each entry carries the origin and the damped,
        /// per-type shear recorded at draw time, so the result is byte-identical to what the
        /// full walk would have produced for the same sprite.</summary>
        private void BakeQueuedObjectSprites(GraphicsDevice graphicsDevice)
        {
            // MISSES first, and unbudgeted: a sprite with no bake at all is drawing as bands,
            // which is a different picture, not a slightly older one.
            foreach (var queued in _objectBakeQueue)
            {
                var key = queued.Key;
                ObjectBakeRequest request = queued.Value;
                if (_bakedObjectCache.ContainsKey(key))
                    continue;
                if (BakeRequest(graphicsDevice, key, request, null, out RenderTarget2D renderTarget, out Vector2 feetInRenderTarget))
                {
                    _bakedObjectCache[key] = NewObjectBake(graphicsDevice, renderTarget, feetInRenderTarget, request.Projection, request.Blur);
                    _bakedObjectCache[key].BakedFadeShare = request.FadeShareFromFeet;
                }
            }

            // Then the leans the sun has moved off, re-rendered into the slot each entry already
            // owns, up to the per-frame budget. Whatever does not fit gets asked for again next
            // frame, because the error that queued it is still there.
            int refreshBudget = MaxShearRefreshesPerFrame;
            foreach (var queued in _objectBakeQueue)
            {
                if (refreshBudget <= 0)
                    break;
                var key = queued.Key;
                ObjectBakeRequest request = queued.Value;
                if (!_bakedObjectCache.TryGetValue(key, out SpriteBake? stale)
                    || (stale.BakedBlur == request.Blur && stale.BakedContactHardness == ContactHardnessNow && stale.BakedDepth == BakeDepthNow
                        && stale.BakedPenumbraStretch == PenumbraStretchNow
                        && Math.Abs(stale.BakedFadeShare - request.FadeShareFromFeet) <= 0.02f
                        && stale.BakedProjection.Same(request.Projection)))
                    continue;
                if (BakeRequest(graphicsDevice, key, request, ObjectBakeScratch(graphicsDevice, stale.SlotClass),
                        out RenderTarget2D refreshedTarget, out Vector2 refreshedFeet))
                {
                    // Re-rendered into the class's scratch and copied over the cell the entry
                    // already owns, so the refresh takes no second cell.
                    ObjectSlot slot = PlaceObjectBake(graphicsDevice, refreshedTarget, stale.SlotClass, stale.Slot);
                    stale.Rt = slot.Page;
                    stale.Slot = slot;
                    stale.FeetInRt = InPage(refreshedFeet, slot);
                    stale.BakedProjection = request.Projection;
                    stale.BakedBlur = request.Blur;
                    stale.BakedContactHardness = ContactHardnessNow;
                    stale.BakedDepth = BakeDepthNow;
                    stale.BakedPenumbraStretch = PenumbraStretchNow;
                    stale.BakedFadeShare = request.FadeShareFromFeet;
                    stale.Content = InPage(_lastBakeContent, slot);
                    stale.SlotClass = _lastBakeClass;
                    stale.BakedScale = _lastBakeScale;
                    refreshBudget--;
                }
                else
                {
                    // The lean grew until the sheared sprite no longer fits a slot. Keeping the
                    // old pixels would freeze that shadow at whatever angle it last fit at, so
                    // hand the slot back and let the draw path fall to bands, which has no such
                    // limit. Only reachable at a very low sun on a sprite near the slot width.
                    if (stale.Slot != null)
                        _objectFreeCellsByClass[stale.SlotClass].Add(stale.Slot);
                    _bakedObjectCache.Remove(key);
                }
            }
        }

        /// <summary>
        /// The rectangle of a slot that actually holds shadow, computed from the same geometry
        /// the bake just drew with. Everything outside it is transparent padding - and until this
        /// existed, every one of those pixels was rasterized anyway, per shadow, per frame: the
        /// cached slots were drawn with a NULL source rect, so a 3-tile crop shadow submitted the
        /// full 400x456 slot to the card and alpha blending obligingly read and wrote 180
        /// thousand pixels to show nine thousand. Five hundred shadows made that a hundred
        /// million pixels a frame of blending nothing over nothing, which is exactly the
        /// fill-without-submission signature the frame clock kept showing and the CPU probes
        /// kept not. (Factorio's shadow-trimming write-up, FFF-227, is the same lesson on the
        /// same kind of sprite.)
        ///
        /// <para>Analytic, not measured from pixels: the sprite lands at a known position, the
        /// shear slides rows sideways by a known amount that is largest at the top row, and the
        /// blur pushes everything outward by its radius. The union of those is the content, no
        /// GPU readback required. Clamped to the slot, snapped outward to whole pixels.</para>
        /// </summary>
        private static Rectangle ContentBounds(Vector2 pos, float widthTexels, float heightTexels, Vector2 feetInRenderTarget, float shear, float blurPixels, int slotWidth, int slotHeight)
        {
            float topShift = shear * (pos.Y - feetInRenderTarget.Y);   // sideways slide of the top row
            float left = Math.Min(pos.X, pos.X + topShift) - blurPixels;
            float right = Math.Max(pos.X + widthTexels, pos.X + widthTexels + topShift) + blurPixels;
            float top = pos.Y - blurPixels;
            float bottom = Math.Max(feetInRenderTarget.Y, pos.Y + heightTexels) + blurPixels;
            int texelLeft = Math.Max(0, (int)left), texelTop = Math.Max(0, (int)top);
            int texelRight = Math.Min(slotWidth, (int)Math.Ceiling(right)), texelBottom = Math.Min(slotHeight, (int)Math.Ceiling(bottom));
            return texelRight <= texelLeft || texelBottom <= texelTop ? new Rectangle(0, 0, slotWidth, slotHeight) : new Rectangle(texelLeft, texelTop, texelRight - texelLeft, texelBottom - texelTop);
        }

        /// <summary>The same, for a sprite laid down by a projection: the bounds the fit test
        /// already worked out, placed at the feet and pushed out by the blur.</summary>
        private static Rectangle ContentBounds(Vector2 feetInRenderTarget, float left, float right, float top, float bottom, float blurPixels, int slotWidth, int slotHeight)
        {
            int texelLeft = Math.Max(0, (int)Math.Floor(feetInRenderTarget.X + left - blurPixels));
            int texelTop = Math.Max(0, (int)Math.Floor(feetInRenderTarget.Y + top - blurPixels));
            int texelRight = Math.Min(slotWidth, (int)Math.Ceiling(feetInRenderTarget.X + right + blurPixels));
            int texelBottom = Math.Min(slotHeight, (int)Math.Ceiling(feetInRenderTarget.Y + bottom + blurPixels));
            return texelRight <= texelLeft || texelBottom <= texelTop ? new Rectangle(0, 0, slotWidth, slotHeight) : new Rectangle(texelLeft, texelTop, texelRight - texelLeft, texelBottom - texelTop);
        }

        /// <summary>What the last successful bake computed as its content rect, for the caller
        /// that stores the cache entry. Single-threaded by construction (bakes run on the main
        /// thread inside RenderingWorld), so a field is safe where an out-param would have to be
        /// threaded through both funnels and the request plumbing.</summary>
        private Rectangle _lastBakeContent = new(0, 0, ObjectRtW, ObjectRtH);
        private int _lastBakeClass;
        private float _lastBakeScale = 4f;

        /// <summary>Which pool a target came from, recovered from its size. Cheaper and less
        /// error-prone than threading the class through every refresh path.</summary>
        private static int ClassOfSlot(RenderTarget2D renderTarget)
        {
            for (int i = 0; i < ObjectSlotClasses.Length; i++)
                if (renderTarget.Width == ObjectSlotClasses[i].W && renderTarget.Height == ObjectSlotClasses[i].H)
                    return i;
            return ObjectSlotClasses.Length - 1;
        }

        /// <summary>
        /// Soften a freshly baked slot IN PLACE: copy it aside, then stamp the copy back nine
        /// times, each shifted by the blur radius and carrying a ninth of the weight. Additive
        /// blending makes that the true mean of nine shifted copies - the core where all nine
        /// land stays solid, the rim fades over the blur radius - which is a cleaner gradient
        /// than the per-frame alpha-compositing trick this replaces, and it runs once per BAKE
        /// (a handful per second on a warm screen) instead of five times per sprite per frame.
        /// </summary>
        /// <param name="feetInSlot">Where the caster meets the ground inside the slot, which is the
        /// row the penumbra is measured from.</param>
        /// <param name="shadowInSlot">Which way the shadow runs inside the slot. Only the direction
        /// is read. Zero falls back to one radius for the whole slot.</param>
        /// <param name="shadowLengthPerHeight">How long the shadow is per unit of caster height, in
        /// the slot's own pixels, which is what decides how far the soft rim is stretched along it.
        /// 0 means the caller cannot say and the rim stays round. See
        /// <see cref="PenumbraElongation"/>.</param>
        /// <param name="rimRadii">The rim's two radii in slot texels, across in X and along in Y,
        /// for a caller that has already held them to the shadow's own extents (see
        /// <see cref="PenumbraHeldToShadow"/>). Zero lets this method work them out from the blur
        /// and the shadow's length, which is right for any slot the projection was baked into.</param>
        private void BlurSlotInPlace(GraphicsDevice graphicsDevice, RenderTarget2D renderTarget, float blurTexels,
            Vector2 feetInSlot = default, Vector2 shadowInSlot = default, float shadowLengthPerHeight = 0f,
            Vector2 rimRadii = default)
        {
            if (blurTexels <= 0f)
                return;
            RenderTarget2D scratch;
            if (renderTarget.Width == CasterRtW && renderTarget.Height == CasterRtH)
            {
                // PreserveContents: cleared on the bind below, and the blur writes every texel.
                _casterBlurScratch ??= VramTally.Track(new RenderTarget2D(graphicsDevice, renderTarget.Width, renderTarget.Height,
                    false, SurfaceFormat.Color, DepthFormat.None, 0, RenderTargetUsage.PreserveContents), "character blur scratch");
                scratch = _casterBlurScratch;
            }
            else if (renderTarget.Width == PlayerSunRtSize && renderTarget.Height == PlayerSunRtSize)
            {
                // The laid-down farmer silhouettes are a size of their own and must not borrow an
                // object class's scratch, which may be smaller and would clip them.
                _playerSunBlurScratch ??= VramTally.Track(new RenderTarget2D(graphicsDevice, renderTarget.Width, renderTarget.Height,
                    false, SurfaceFormat.Color, DepthFormat.None, 0, RenderTargetUsage.PreserveContents), "farmer sun blur scratch");
                scratch = _playerSunBlurScratch;
            }
            else
            {
                int slotClass = ClassOfSlot(renderTarget);
                // PreserveContents: cleared on the bind below, and the blur writes every texel.
                _objectBlurScratches[slotClass] ??= VramTally.Track(new RenderTarget2D(graphicsDevice, renderTarget.Width, renderTarget.Height,
                    false, SurfaceFormat.Color, DepthFormat.None, 0, RenderTargetUsage.PreserveContents), "object blur scratch");
                scratch = _objectBlurScratches[slotClass]!;
            }
            graphicsDevice.SetRenderTarget(scratch);
            graphicsDevice.Clear(Color.Transparent);
            _renderTargetSpriteBatch!.Begin(SpriteSortMode.Deferred, BlendState.Opaque, SamplerState.PointClamp);
            _renderTargetSpriteBatch.Draw(renderTarget, Vector2.Zero, Color.White);
            _renderTargetSpriteBatch.End();
            graphicsDevice.SetRenderTarget(renderTarget);
            graphicsDevice.Clear(Color.Transparent);
            // A ninth each sums to the silhouette; BakeDepthNow ninths each deepens the soft edge past a
            // strength of 1, by the share the draw's own deepening leaves over, and the target clamps
            // the core at full (see BakeDepthNow).
            Color weight = Color.White * (BakeDepthNow / Taps9.Length);
            // One radius for the whole slot unless the contact-hardness dial asks for the real
            // shape, in which case the slot is blurred in bands that soften with distance from the
            // feet. The bands are cut ACROSS the shadow's own direction, which the caller knows and
            // this method could not work out from the pixels; the scissor is what keeps each band's
            // taps reading their neighbours instead of clipping at the band's edge, so there is no
            // seam between one radius and the next.
            //
            // This is bake-time work. A caster is blurred when it is first laid down and again only
            // when the sun has moved far enough to re-bake it, so the extra passes are not a
            // per-frame cost; the draw pass still stamps one card.
            // The rim's SHAPE: round unless the sun's own height says otherwise. Worked out here
            // from the shadow's length for a slot the projection is already baked into, or handed
            // in ready-made for a slot that bakes upright and is squashed at draw time. Either way
            // the pair is area-preserving, so turning this on restyles the soft edge without making
            // it broader or thinner overall - how much softness there is stays the blur dial's
            // business.
            float acrossRadius, alongRadius;
            if (rimRadii.X > 0f && rimRadii.Y > 0f)
            {
                acrossRadius = rimRadii.X;
                alongRadius = rimRadii.Y;
            }
            else
            {
                float root = (float)Math.Sqrt(PenumbraElongation(shadowLengthPerHeight));
                acrossRadius = blurTexels / root;
                alongRadius = blurTexels * root;
            }
            Vector2 alongUnit = new(0f, -1f);
            if (shadowInSlot.LengthSquared() >= 1e-6f)
            {
                shadowInSlot.Normalize();
                alongUnit = shadowInSlot;
            }
            // A round rim takes the offsets untouched rather than turning them into the shadow's
            // frame and back again: the round trip is exact in arithmetic and not in floats, and
            // a dial at 0 has to give back the earlier releases' picture to the texel.
            bool roundRim = acrossRadius == alongRadius;
            Vector2 ShapedTap(Vector2 tap, float scale)
            {
                if (roundRim)
                    return tap * (alongRadius * scale);
                float along = (tap.X * alongUnit.X + tap.Y * alongUnit.Y) * alongRadius;
                float across = (tap.Y * alongUnit.X - tap.X * alongUnit.Y) * acrossRadius;
                return new Vector2(along * alongUnit.X - across * alongUnit.Y,
                                   along * alongUnit.Y + across * alongUnit.X) * scale;
            }
            if (ContactHardnessNow <= 0f || shadowInSlot.LengthSquared() < 1e-6f)
            {
                _renderTargetSpriteBatch.Begin(SpriteSortMode.Deferred, SumTaps, SamplerState.LinearClamp);
                foreach (Vector2 tap in Taps9)
                    _renderTargetSpriteBatch.Draw(scratch, ShapedTap(tap, 1f), weight);
                _renderTargetSpriteBatch.End();
                return;
            }
            bool acrossRows = Math.Abs(shadowInSlot.Y) >= Math.Abs(shadowInSlot.X);
            float direction = acrossRows ? Math.Sign(shadowInSlot.Y) : Math.Sign(shadowInSlot.X);
            float feetAlong = acrossRows ? feetInSlot.Y : feetInSlot.X;
            int extent = acrossRows ? renderTarget.Height : renderTarget.Width;
            // How far the tip is from the feet along this axis: whatever is left of the slot on the
            // side the shadow runs to. Bands past that are empty and cost a clipped draw at worst.
            float reach = Math.Max(1f, direction > 0 ? extent - feetAlong : feetAlong);
            // ONE integer edge per boundary, shared by the band on either side of it. Rounding each
            // band's own start and end separately leaves the row between floor and ceil written by
            // NEITHER scissor, and an unwritten row in a shadow is a clear line straight through
            // it. That is not a subtle artifact: it is a bright seam, and it shipped for the length
            // of one build.
            Span<int> edges = stackalloc int[PenumbraBands + 1];
            for (int edge = 0; edge <= PenumbraBands; edge++)
                edges[edge] = (int)Math.Round(feetAlong + direction * (edge / (float)PenumbraBands) * reach);
            // The ends reach the slot's own edges, so the first band also owns whatever lies behind
            // the feet (a solid's near edge dips past the contact row) and the last owns the tip.
            edges[0] = direction > 0 ? 0 : extent;
            edges[PenumbraBands] = direction > 0 ? extent : 0;
            Rectangle previousScissor = graphicsDevice.ScissorRectangle;
            for (int band = 0; band < PenumbraBands; band++)
            {
                int from = Math.Min(edges[band], edges[band + 1]);
                int to = Math.Max(edges[band], edges[band + 1]);
                from = Math.Clamp(from, 0, extent);
                to = Math.Clamp(to, 0, extent);
                Rectangle scissor = acrossRows
                    ? new Rectangle(0, from, renderTarget.Width, to - from)
                    : new Rectangle(from, 0, to - from, renderTarget.Height);
                if (scissor.Width <= 0 || scissor.Height <= 0)
                    continue;
                // The contact ramp is a FRACTION here, not a radius: the rim already has its two
                // radii and this band takes the same share of both, so the shape stays the shape
                // all the way along and only the size changes.
                float bandScale = PenumbraRadiusAt(blurTexels, (band + 0.5f) / PenumbraBands) / Math.Max(blurTexels, 1e-3f);
                graphicsDevice.ScissorRectangle = scissor;
                _renderTargetSpriteBatch.Begin(SpriteSortMode.Deferred, SumTaps, SamplerState.LinearClamp,
                    null, ScissorRaster);
                foreach (Vector2 tap in Taps9)
                    _renderTargetSpriteBatch.Draw(scratch, ShapedTap(tap, bandScale), weight);
                _renderTargetSpriteBatch.End();
            }
            graphicsDevice.ScissorRectangle = previousScissor;
        }

        /// <summary>How many softness steps a baked shadow is blurred in. Each one is a scissored
        /// pass over the slot at bake time, so the count buys smoothness against bake cost. The
        /// step between neighbouring radii is the blur radius times the hardness over this, which
        /// at the widest the dial goes is about eight tenths of a pixel and at the author's own
        /// settings about half of one: small enough that the blur on either side of the boundary
        /// covers it. What is NOT forgiving is the boundary itself, which is why the edges are
        /// computed once as integers and shared (see the loop).</summary>
        private const int PenumbraBands = 6;

        /// <summary>Scissor without culling: the bake slots are drawn as plain quads and some of
        /// them arrive from a projection with a negative determinant.</summary>
        private static readonly RasterizerState ScissorRaster = new() { ScissorTestEnable = true, CullMode = CullMode.None };

        /// <summary>Run one queued request, whichever of the two kinds of bake it is.</summary>
        /// <summary>Marks a bake key as a shaken caster's own (see <see cref="EmitObject"/>). Not a
        /// flip the game has; taken off before the sprite is drawn into the bake.</summary>
        private const SpriteEffects ShakenMarker = (SpriteEffects)4;

        private bool BakeRequest(GraphicsDevice graphicsDevice, (Texture2D texture, Rectangle sourceRect, SpriteEffects effect) key,
            ObjectBakeRequest request, RenderTarget2D? into, out RenderTarget2D renderTarget, out Vector2 feetInRenderTarget)
        {
            if (request.ColumnSources != null && request.ColumnLevels != null)
                return BakeTileColumn(graphicsDevice, key.texture, request.ColumnSources, request.ColumnLevels,
                    request.ColumnOrients, request.ColumnSources.Length, request.Projection, request.Blur, out renderTarget, out feetInRenderTarget, into,
                    request.ColumnOf);
            return BakeObjectSprite(graphicsDevice, key.texture, key.sourceRect, request.BaseOrigin, key.effect & ~ShakenMarker,
                request.Projection, request.Blur, out renderTarget, out feetInRenderTarget, into, request.FadeShareFromFeet);
        }

        /// <summary>The player's shadow-length setting, remembered when the sun is computed so the
        /// object pass can reach it. Both callers of <see cref="DrawObjectShadows"/> set it.</summary>
        private float _sunLengthScale = 1f;

        /// <summary>How much the ground is foreshortened on screen, this pass; see
        /// <see cref="ModConfig.ShadowGroundForeshortening"/>.</summary>
        private float _groundForeshortening = 0.58f;

        /// <summary>The people's own, this pass; see
        /// <see cref="ModConfig.ShadowCharacterGroundForeshortening"/>.</summary>
        private float _characterGroundForeshortening = 1f;

        /// <summary>
        /// The source rect a tree's canopy is really drawn from, which is not always the first
        /// column of its sheet.
        /// </summary>
        /// <remarks>
        /// Tree.draw picks between three columns of the same 48x96 rect: the plain one, the one at
        /// x=48 for a tree carrying seed or not yet shaken today, and the one at x=96 for a mossy
        /// tree. Everything here that draws a tree - its shadow, its reflection, and the stencil
        /// that keeps the water effect off it - took the first column unconditionally, so a desert
        /// palm holding a coconut was masked with the shape of a palm holding nothing. Reported as
        /// the water effect running over the palm fronds around the oasis, which is exactly what a
        /// mis-shaped stencil looks like from above.
        /// </remarks>
        internal static Rectangle TreeCanopySourceRect(Tree tree)
        {
            Rectangle canopySourceRect = Tree.treeTopSourceRect;
            var data = tree.GetData();
            canopySourceRect.X = tree.hasMoss.Value ? 96
                   : (data != null
                      && ((data.UseAlternateSpriteWhenSeedReady && tree.hasSeed.Value)
                          || (data.UseAlternateSpriteWhenNotShaken && !tree.wasShakenToday.Value)))
                     ? 48
                     : 0;
            return canopySourceRect;
        }

        /// <summary>The kinds of caster that carry their own shadow length and softness. The split
        /// is the one the draw pass already made when the numbers were constants; naming it is what
        /// lets a player reach them.</summary>
        internal enum ShadowKind { Trees, SmallTrees, Bushes, Crops, Grass, Objects, Buildings }

        /// <summary>Per-kind length ceilings and softness multipliers, read from config once per
        /// pass rather than per caster. Sized from the enum so adding a kind cannot leave a hole.</summary>
        private readonly float[] _kindLengthCaps = new float[Enum.GetValues<ShadowKind>().Length];
        private readonly float[] _kindSoftness = new float[Enum.GetValues<ShadowKind>().Length];
        private readonly float[] _kindLean = new float[Enum.GetValues<ShadowKind>().Length];

        /// <summary>Which setting holds this kind's length ceiling. The one place the mapping is
        /// written down: the draw pass and the diagnostic both come here, so a report can no longer
        /// quote a number the renderer stopped using.</summary>
        internal static float LengthCapFor(ModConfig config, ShadowKind kind) => kind switch
        {
            ShadowKind.Trees => config.ShadowLengthTrees,
            ShadowKind.SmallTrees => config.ShadowLengthSmallTrees,
            ShadowKind.Bushes => config.ShadowLengthBushes,
            ShadowKind.Crops => config.ShadowLengthCrops,
            ShadowKind.Grass => config.ShadowLengthGrass,
            ShadowKind.Buildings => config.ShadowLengthBuildings,
            _ => config.ShadowLengthObjects,
        };

        /// <summary>Which setting holds this kind's lean, as a fraction of the sun's angle.</summary>
        internal static float LeanFor(ModConfig config, ShadowKind kind) => kind switch
        {
            ShadowKind.Trees => config.ShadowLeanTrees,
            ShadowKind.SmallTrees => config.ShadowLeanSmallTrees,
            ShadowKind.Bushes => config.ShadowLeanBushes,
            ShadowKind.Crops => config.ShadowLeanCrops,
            ShadowKind.Grass => config.ShadowLeanGrass,
            ShadowKind.Buildings => config.ShadowLeanBuildings,
            _ => config.ShadowLeanObjects,
        };

        /// <summary>Which setting holds this kind's softness multiplier.</summary>
        internal static float SoftnessFor(ModConfig config, ShadowKind kind) => kind switch
        {
            ShadowKind.Trees => config.ShadowSoftnessTrees,
            ShadowKind.SmallTrees => config.ShadowSoftnessSmallTrees,
            ShadowKind.Bushes => config.ShadowSoftnessBushes,
            ShadowKind.Crops => config.ShadowSoftnessCrops,
            ShadowKind.Grass => config.ShadowSoftnessGrass,
            ShadowKind.Buildings => config.ShadowSoftnessBuildings,
            _ => config.ShadowSoftnessObjects,
        };

        /// <summary>Take this frame's per-kind settings, so the draw pass reads an array rather than
        /// walking a switch per caster. Called wherever <see cref="_sunLengthScale"/> is set, which
        /// is both entries into the object pass.</summary>
        private void CaptureKindTuning(ModConfig config)
        {
            _contactPoolStrength = MathHelper.Clamp(config.ContactShadowStrength, 0f, 1f);
            _treeCrownTowardCamera = config.TreeShadowCrownTowardCamera;
            _contactPoolPeopleStrength = MathHelper.Clamp(config.ContactShadowPeopleStrength, 0f, 1f);
            foreach (ShadowKind kind in Enum.GetValues<ShadowKind>())
            {
                _kindLengthCaps[(int)kind] = LengthCapFor(config, kind);
                _kindSoftness[(int)kind] = SoftnessFor(config, kind);
                _kindLean[(int)kind] = LeanFor(config, kind);
            }
            _groundForeshortening = config.ShadowGroundForeshortening;
            _characterGroundForeshortening = PeopleGroundForeshortening(config);
            _shadowModel = config.DirectionalShadowModel;
            // Eased once per game tick, both ways, so the switch fades fences' shadows in and out
            // rather than popping them (the object pass can run more than once a tick).
            if (Game1.ticks != _fenceShadowTick)
            {
                _fenceShadowTick = Game1.ticks;
                float target = config.DirectionalShadowFences ? 1f : 0f;
                float stepped = _fenceShadowPresence + MathHelper.Clamp(target - _fenceShadowPresence, -FenceShadowFadePerTick, FenceShadowFadePerTick);
                _fenceShadowPresence = Determinism.Settle(stepped, target);
            }
        }

        /// <summary>How present fences' shadows are, eased toward the Fence shadows switch.</summary>
        private float _fenceShadowPresence = 1f;
        private int _fenceShadowTick = -1;
        private const float FenceShadowFadePerTick = 0.05f;

        /// <summary>Whether this kind casts at all this frame: its own length dial above zero.
        ///
        /// <para>A shadow with no length is no shadow, so the bottom of each kind's dial is where
        /// that kind is switched off, and the check sits BEFORE the work rather than inside the
        /// draw. That is the whole point of it. On a farm screen measured 2026-09-01, 158 of the
        /// 200 casters the object pass drew were tufts of grass, and object shadows cost 0.252 ms
        /// of processor time against a noise floor of 0.005. There was no way to spend less of
        /// that without giving up every object shadow on the map: the per-kind dials are length,
        /// softness and lean, and all three are appearance, so a player who turned them all the
        /// way down - which is exactly what was reported - changed how the grass shadows looked
        /// and not how many were drawn.</para>
        ///
        /// <para>Nothing pops. The dial's old floor was 0.05, where a shadow is already a few
        /// pixels of smudge under the thing casting it, so the last step down to nothing is
        /// smaller than any step before it.</para>
        /// </summary>
        private bool KindCasts(ShadowKind kind) => _kindLengthCaps[(int)kind] > 0f;

        /// <summary>Which shape this frame's shadows are. Read once per pass beside the rest of the
        /// per-frame tuning, so the draw never reaches for the config.</summary>
        private ShadowModel _shadowModel = ShadowModel.Modern;

        /// <summary>True while the 1.6 shapes are chosen.</summary>
        private bool ClassicShadowShapes => _shadowModel == ShadowModel.Classic;

        /// <summary>This caster's own reach: its kind's ceiling, scaled by the overall length slider.
        ///
        /// <para>
        /// The ceiling is the ONLY lever that may be pulled to stop a canopy cast detaching from its
        /// own trunk. Two constants used to damp the tree's and the props' sun ANGLE instead, at 0.38
        /// and 0.6 of the character angle, and that is a different sun for each of them. The geometry
        /// says so plainly: the silhouette is sheared by <c>-sin(rot)&#183;stretch</c> sideways and
        /// <c>cos(rot)&#183;stretch</c> upward, so the tip lands at an angle of exactly <c>-rot</c>
        /// and the stretch cancels out of it. Shortening a shadow leaves its direction alone; damping
        /// the angle moves the sun.
        /// </para>
        ///
        /// <para>
        /// Reported, correctly, as two suns: at six in the morning the player's shadow pointed one
        /// way and every tree's pointed another, and the reporter had measured the difference in
        /// clock hours before writing in. Everything the sun casts takes one angle, and these
        /// ceilings decide only how far each thing reaches.
        /// </para></summary>
        private float LengthOf(float stretch, ShadowKind kind) => LengthCap(stretch, _kindLengthCaps[(int)kind]);

        /// <summary>This caster's own soft edge: the overall blur times its kind's softness.
        ///
        /// <para>A blur radius is in screen pixels, so the same number is a soft edge on a short
        /// shadow and a hard one on a long one. That is why raising the crop ceiling in 1.5.4 read
        /// as "sharper" without anything about the blur changing: the same five pixels were now
        /// sitting on a shadow nearly twice as long.</para></summary>
        private float SoftnessOf(float blur, ShadowKind kind) => blur * _kindSoftness[(int)kind];

        /// <summary>This caster's own lean. 1 is the sun; less is a shorter, more upright shadow
        /// that no longer points where the sun says, which is a look rather than a correction.
        ///
        /// <para>Length and lean are not interchangeable. The ceiling decides how far a shadow
        /// reaches, the lean decides its shape: at a sun 64 degrees off vertical, a crop capped at
        /// 0.55 puts its tip 9.9 px sideways and 4.8 px down at full lean, and 6.8 by 8.6 at 0.6.
        /// Same ceiling, and only the second one reads as a plant standing on soil.</para></summary>
        /// <remarks>
        /// The damping is spent on the day's SWING, never on the bearing: a kind that leans half
        /// as much should lean half as far off noon, not point half way back toward a noon the
        /// player has moved. See <see cref="SunSweepOnly"/> for what that costs when it is missed.
        /// With the bearing at 0, which is every earlier release, this is the old multiply exactly.
        /// </remarks>
        private float LeanOf(float rotation, ShadowKind kind)
            => SunBearingRadiansNow + SunSweepOnly(rotation) * _kindLean[(int)kind];

        /// <summary>
        /// How far a shadow of this KIND may reach, as a fraction of the sprite's own height.
        ///
        /// <para>
        /// The caps are what keep a tree from throwing a shadow across the whole screen and a
        /// fence from looking like a flagpole, and they were absolute: the sun's own stretch runs
        /// past 0.4 for most of the day, so a small object sat pinned at its cap from mid-morning
        /// to mid-afternoon and the length slider did nothing at all for anything but people. The
        /// report was that benches, lightning rods and fences have no shadow worth the name "despite
        /// player shadow sits at value 1.0", which is exactly what a dead slider looks like.
        /// </para>
        ///
        /// <para>
        /// Scaling the cap by the setting keeps every proportion the caps were chosen for and hands
        /// the length back to the player: at the default 1.18 a fence reaches a little further than
        /// it used to, and at the top of the slider everything on screen casts a long evening
        /// shadow together.
        /// </para>
        /// </summary>
        private float LengthCap(float stretch, float cap) => Math.Min(stretch, cap * _sunLengthScale);

        /// <summary>Sprites refused a slot because nothing is big enough, logged once each. A
        /// refusal means that shadow draws as bands instead of a silhouette for as long as it is
        /// on screen, so a steady miss count is a picture problem before it is a speed one, and
        /// the report showing "7 misses a frame" with no way to ask WHICH seven is a diagnostic
        /// that only tells you to start guessing.</summary>
        private readonly System.Collections.Generic.HashSet<Rectangle> _oversizeLogged = [];

        private readonly System.Collections.Generic.HashSet<string> _columnRefusalLogged = [];

        private void NoteColumnRefusal(string why)
        {
            if (DiagnosticMonitor == null || !_columnRefusalLogged.Add(why))
                return;
            DiagnosticMonitor.Log($"[shadow] tile column not baked: {why} - it draws banded.", LogLevel.Debug);
        }

        private void NoteOversize(Rectangle sourceRect, Vector2 baseOrigin, ShadowProjection projection)
        {
            if (DiagnosticMonitor == null || !_oversizeLogged.Add(sourceRect))
                return;
            float coarsest = BakeScales[^1];
            projection.Bounds(sourceRect.Width * coarsest, sourceRect.Height * coarsest, baseOrigin.X * coarsest, baseOrigin.Y * coarsest,
                out float left, out float right, out float top, out float bottom);
            float neededWidth = right - left;
            float neededHeight = bottom - top;
            DiagnosticMonitor.Log($"[shadow] sprite {sourceRect.Width}x{sourceRect.Height} needs {neededWidth:0}x{neededHeight:0} even baked at "
                + $"{coarsest:0}x - larger than the biggest slot ({ObjectSlotClasses[^1].W}x{ObjectSlotClasses[^1].H}), "
                + "so it draws banded.", LogLevel.Debug);
        }

        /// <summary>
        /// Screen pixels of silhouette per slot texel, best first. Four is one texel per screen
        /// pixel, which is what every sprite that fits a slot has always been given.
        ///
        /// <para>The coarser two exist for the sprites that fit nothing. Forest had twenty of
        /// them, and a sprite the largest slot cannot take at 4× was not a sprite without a
        /// shadow - it was a sprite drawing the BANDED fallback, permanently: seven flat steps of
        /// opacity where every one of its neighbours has a smooth gradient, for the rest of the
        /// session, since the fit test is the same every frame. Halving the bake resolution
        /// quarters the slot a silhouette needs, and a shadow is a blurred black shape, so its
        /// edge at half resolution is a thing nobody can point at. The banding was.</para>
        ///
        /// <para>Only reached after the largest slot has refused, so nothing that fits today
        /// changes: 4× is tried first and produces exactly the pixels it always did.</para>
        /// </summary>
        private static readonly float[] BakeScales = [4f, 2f, 1f];

        /// <summary>
        /// Pick the bake scale and slot for a silhouette: the finest scale that fits anything,
        /// and at that scale the smallest class that takes it. Returns false only when even the
        /// coarsest scale overflows the largest slot, which is the caller's cue to fall back to
        /// the banded draw.
        ///
        /// <para>A refresh (<paramref name="into"/> set) must keep the slot the entry already
        /// owns, so the class is fixed and only the scale is free - which is what lets a lean
        /// that has grown past the slot drop a scale instead of losing its bake.</para>
        ///
        /// <para>The blur is in SCREEN pixels but stamped in slot texels, so it scales with
        /// everything else; at 4× that multiplier is exactly one and the arithmetic is the
        /// arithmetic this has always done.</para>
        /// </summary>
        private bool ChooseBakeFit(float sourceWidth, float sourceHeight, float shear, float blurPixels, RenderTarget2D? into,
            out int slotClass, out float scale, out float blurTexels)
        {
            if (sourceWidth > 0f && sourceHeight > 0f)
            {
                foreach (float candidateScale in BakeScales)
                {
                    float texelBlur = blurPixels * (candidateScale / 4f);
                    float spriteWidth = sourceWidth * candidateScale, spriteHeight = sourceHeight * candidateScale;
                    float neededWidth = spriteWidth + Math.Abs(shear) * spriteHeight + 2f * texelBlur;
                    float neededHeight = spriteHeight + texelBlur;
                    int candidateClass = into != null ? ClassOfSlot(into) : ObjectSlotClassFor(neededWidth, neededHeight);
                    if (candidateClass < 0)
                        continue;
                    if (into != null && (neededWidth > into.Width || neededHeight > into.Height - 8f))
                        continue;
                    slotClass = candidateClass;
                    scale = candidateScale;
                    blurTexels = texelBlur;
                    return true;
                }
            }
            slotClass = -1;
            scale = 0f;
            blurTexels = 0f;
            return false;
        }

        /// <summary>The same question for a sprite laid down by a projection. The laid-down
        /// bounds come back with the answer, because the bake places the feet from them and the
        /// content rect is read off them, and they are not worth computing twice.</summary>
        private bool ChooseBakeFit(Rectangle sourceRect, Vector2 baseOrigin, ShadowProjection projection, float blurPixels, RenderTarget2D? into,
            out int slotClass, out float scale, out float blurTexels, out float rimTexels,
            out float left, out float right, out float top, out float bottom)
        {
            left = right = top = bottom = 0f;
            // How far the stamped rim reaches from the silhouette. A round rim of radius r reaches
            // r, and an ellipse of the same area with this ratio reaches r times the root of the
            // ratio along its long axis. The slack the slot keeps has to cover the longer of the
            // two or the soft edge is cut off square at the slot's border, which draws a straight
            // bright line across the shadow. At a dial of 0 the ratio is one and this arithmetic
            // is exactly the arithmetic every earlier release did.
            float rimGrowth = (float)Math.Sqrt(PenumbraElongation(
                (float)Math.Sqrt(projection.AlongX * projection.AlongX + projection.AlongY * projection.AlongY)));
            if (!sourceRect.IsEmpty)
            {
                foreach (float candidateScale in BakeScales)
                {
                    float texelBlur = blurPixels * (candidateScale / 4f);
                    float texelRim = texelBlur * rimGrowth;
                    projection.Bounds(sourceRect.Width * candidateScale, sourceRect.Height * candidateScale, baseOrigin.X * candidateScale, baseOrigin.Y * candidateScale,
                        out left, out right, out top, out bottom);
                    float neededWidth = right - left + 2f * texelRim;
                    float neededHeight = bottom - top + 2f * texelRim + 1f;
                    int candidateClass = into != null ? ClassOfSlot(into) : ObjectSlotClassFor(neededWidth, neededHeight);
                    if (candidateClass < 0)
                        continue;
                    if (into != null && (neededWidth > into.Width || neededHeight > into.Height - 8f))
                        continue;
                    slotClass = candidateClass;
                    scale = candidateScale;
                    blurTexels = texelBlur;
                    rimTexels = texelRim;
                    return true;
                }
            }
            slotClass = -1;
            scale = 0f;
            blurTexels = 0f;
            rimTexels = 0f;
            return false;
        }

        /// <summary>Would a bake of this sprite, laid down like this, fit any slot at any scale? The
        /// same arithmetic <see cref="BakeObjectSprite"/> does before it commits to anything, asked
        /// by the draw path so a hopeless request is never made rather than being made and refused
        /// every frame.</summary>
        private bool ObjectBakeCouldFit(Rectangle sourceRect, Vector2 baseOrigin, ShadowProjection projection, float blurPixels)
            => ChooseBakeFit(sourceRect, baseOrigin, projection, blurPixels, null, out _, out _, out _, out _, out _, out _, out _, out _);

        /// <summary>The smallest slot class that fits a silhouette of this size, or -1 if even the
        /// largest cannot take it.</summary>
        private static int ObjectSlotClassFor(float neededWidth, float neededHeight)
        {
            for (int i = 0; i < ObjectSlotClasses.Length; i++)
                if (neededWidth <= ObjectSlotClasses[i].W && neededHeight <= ObjectSlotClasses[i].H - 8f)
                    return i;
            return -1;
        }

        /// <summary>The target a bake of the given class is drawn into before it goes to its cell.</summary>
        private RenderTarget2D ObjectBakeScratch(GraphicsDevice graphicsDevice, int slotClass)
        {
            if (_objectBakeScratches[slotClass] is { IsDisposed: false } scratch)
                return scratch;
            (int w, int h, _) = ObjectSlotClasses[slotClass];
            // PreserveContents: a refresh re-renders it and the copy reads it after later binds.
            scratch = VramTally.Track(new RenderTarget2D(graphicsDevice, w, h, false,
                SurfaceFormat.Color, DepthFormat.None, 0, RenderTargetUsage.PreserveContents),
                $"object bake scratch {w}x{h}");
            _objectBakeScratches[slotClass] = scratch;
            return scratch;
        }

        /// <summary>Side of the shared page: the two smaller classes and the pools (see ObjectSlot).</summary>
        private const int ObjectSharedPageSide = 4096;
        /// <summary>Side of a page of the tree class, and of an overflow page (see OpenOverflowPage).</summary>
        private const int ObjectTreePageSide = 2048;
        /// <summary>Clear texels round every cell, so a draw that reads a texel past its content
        /// never reads a neighbour's shadow.</summary>
        private const int ObjectAtlasGutter = 2;
        /// <summary>The classes a shared page holds, top down. The tree class is the last.</summary>
        private static readonly int[] SharedPageClasses = [0, 1];

        private static (int StrideX, int StrideY) CellStride(int slotClass)
            => (ObjectSlotClasses[slotClass].W + 2 * ObjectAtlasGutter, ObjectSlotClasses[slotClass].H + 2 * ObjectAtlasGutter);

        /// <summary>Rows a class gets on its page: enough for its cap on one screen, so a single
        /// screen fits on one shared page. A split screen doubles the caps and opens a second.</summary>
        private static int RowsFor(int slotClass, int pageSide)
        {
            (int strideX, int strideY) = CellStride(slotClass);
            int perRow = pageSide / strideX;
            int wanted = (ObjectSlotClasses[slotClass].Cap + perRow - 1) / perRow;
            return Math.Min(wanted, pageSide / strideY);
        }

        /// <summary>Lease a cell of the given class, opening a new page of its kind when none is free.</summary>
        private ObjectSlot LeaseObjectCell(GraphicsDevice graphicsDevice, int slotClass)
        {
            var free = _objectFreeCellsByClass[slotClass];
            if (free.Count == 0)
            {
                if (Array.IndexOf(SharedPageClasses, slotClass) < 0)
                    OpenTreePage(graphicsDevice, slotClass);
                else if (!_objectSharedPageOpen)
                    OpenSharedPage(graphicsDevice);
                else
                    OpenOverflowPage(graphicsDevice, slotClass);
            }
            ObjectSlot leased = free[^1];
            free.RemoveAt(free.Count - 1);
            return leased;
        }

        private RenderTarget2D NewObjectPage(GraphicsDevice graphicsDevice, int side, string what)
        {
            // PreserveContents: the cells are CACHED across frames (see PreparePlayer), and a
            // page is bound again for every bake that lands on it.
            var page = VramTally.Track(new RenderTarget2D(graphicsDevice, side, side, false,
                SurfaceFormat.Color, DepthFormat.None, 0, RenderTargetUsage.PreserveContents), what);
            graphicsDevice.SetRenderTarget(page);
            graphicsDevice.Clear(Color.Transparent);
            _objectAtlasPages.Add(page);
            return page;
        }

        /// <summary>Lay a class's cells into rows of a page from <paramref name="top"/> down, and
        /// return the first row below them. Pushed so they are handed out from the top-left, which
        /// keeps a page in light use in one corner.</summary>
        private int AddCells(RenderTarget2D page, int pageSide, int slotClass, int top, int rows)
        {
            (int strideX, int strideY) = CellStride(slotClass);
            (int w, int h, _) = ObjectSlotClasses[slotClass];
            var free = _objectFreeCellsByClass[slotClass];
            for (int row = rows - 1; row >= 0; row--)
                for (int column = pageSide / strideX - 1; column >= 0; column--)
                    free.Add(new ObjectSlot
                    {
                        Page = page,
                        Cell = new Rectangle(column * strideX + ObjectAtlasGutter, top + row * strideY + ObjectAtlasGutter, w, h),
                    });
            return top + rows * strideY;
        }

        private void OpenSharedPage(GraphicsDevice graphicsDevice)
        {
            RenderTarget2D page = NewObjectPage(graphicsDevice, ObjectSharedPageSide, "object shadow pages (shared)");
            _objectSharedPageOpen = true;
            int top = 0;
            foreach (int slotClass in SharedPageClasses)
            {
                int rows = RowsFor(slotClass, ObjectSharedPageSide);
                top = AddCells(page, ObjectSharedPageSide, slotClass, top, rows);
                _objectCellsOpen += rows * (ObjectSharedPageSide / CellStride(slotClass).StrideX);
            }
            // The rows left under the cells are where the contact pools' stacks go (see
            // StackedPoolArea), on the first shared page only, so the pools share its texture.
            if (_objectPoolStripPage == null && ObjectSharedPageSide - top > 0)
            {
                _objectPoolStripPage = page;
                _objectPoolStrip = new Rectangle(0, top, ObjectSharedPageSide, ObjectSharedPageSide - top);
            }
        }

        private void OpenTreePage(GraphicsDevice graphicsDevice, int slotClass)
        {
            RenderTarget2D page = NewObjectPage(graphicsDevice, ObjectTreePageSide, "object shadow pages (trees)");
            int rows = ObjectTreePageSide / CellStride(slotClass).StrideY;
            AddCells(page, ObjectTreePageSide, slotClass, 0, rows);
            _objectCellsOpen += rows * (ObjectTreePageSide / CellStride(slotClass).StrideX);
        }

        /// <summary>
        /// More cells of one class than the shared page holds. The shared page is sized for each
        /// class's cap on one screen, but the arrival walk bakes the whole map up to the total cap
        /// before eviction trims each class back, and a town at a wide window takes a hundred more
        /// small cells than that for a while. A second shared page for them held 64 MB for a
        /// handful of shadows (measured: 148 MB of pages in Town against 82 before the atlas), so
        /// an overflow is a smaller page of the one class that ran out. The few shadows on it are
        /// a second texture, which costs a few draw calls and nothing else.
        /// </summary>
        private void OpenOverflowPage(GraphicsDevice graphicsDevice, int slotClass)
        {
            (int w, int h, _) = ObjectSlotClasses[slotClass];
            RenderTarget2D page = NewObjectPage(graphicsDevice, ObjectTreePageSide, $"object shadow pages (overflow {w}x{h})");
            int rows = ObjectTreePageSide / CellStride(slotClass).StrideY;
            AddCells(page, ObjectTreePageSide, slotClass, 0, rows);
            _objectCellsOpen += rows * (ObjectTreePageSide / CellStride(slotClass).StrideX);
        }

        /// <summary>Copy a finished bake from its class's scratch into a cell: the one it names, or
        /// a fresh lease. Opaque, so the cell ends up exactly the scratch, clear texels included,
        /// whatever was there before.</summary>
        private ObjectSlot PlaceObjectBake(GraphicsDevice graphicsDevice, RenderTarget2D scratch, int slotClass, ObjectSlot? into)
        {
            ObjectSlot slot = into ?? LeaseObjectCell(graphicsDevice, slotClass);
            graphicsDevice.SetRenderTarget(slot.Page);
            _renderTargetSpriteBatch!.Begin(SpriteSortMode.Deferred, BlendState.Opaque, SamplerState.PointClamp);
            _renderTargetSpriteBatch.Draw(scratch, new Vector2(slot.Cell.X, slot.Cell.Y), Color.White);
            _renderTargetSpriteBatch.End();
            return slot;
        }

        /// <summary>A point of a bake, moved from its scratch into the page its cell is on.</summary>
        private static Vector2 InPage(Vector2 pointInScratch, ObjectSlot slot)
            => pointInScratch + new Vector2(slot.Cell.X, slot.Cell.Y);

        /// <summary>A bake's content, moved into the page; the whole cell for an empty one.</summary>
        private static Rectangle InPage(Rectangle contentInScratch, ObjectSlot slot)
            => contentInScratch.IsEmpty ? slot.Cell
                : new Rectangle(contentInScratch.X + slot.Cell.X, contentInScratch.Y + slot.Cell.Y, contentInScratch.Width, contentInScratch.Height);

        /// <summary>The cache entry for a bake just drawn into its class's scratch: copied into a
        /// cell, and its feet and content carried into the page with it.</summary>
        private SpriteBake NewObjectBake(GraphicsDevice graphicsDevice, RenderTarget2D scratch, Vector2 feetInScratch,
            ShadowProjection projection, float blur)
        {
            ObjectSlot slot = PlaceObjectBake(graphicsDevice, scratch, _lastBakeClass, null);
            return new SpriteBake
            {
                Rt = slot.Page, Slot = slot, FeetInRt = InPage(feetInScratch, slot), BakedProjection = projection, BakedBlur = blur,
                BakedContactHardness = ContactHardnessNow, BakedDepth = BakeDepthNow, BakedPenumbraStretch = PenumbraStretchNow,
                Content = InPage(_lastBakeContent, slot), SlotClass = _lastBakeClass, BakedScale = _lastBakeScale,
                LastUsedTick = SharedTicks.Now,
            };
        }

        /// <summary>Total cells the pages hold, for the over-cap diagnostic.</summary>
        private int ObjectSlotsAllocated() => _objectCellsOpen;

        private void DrawObjectShadows(SpriteBatch spriteBatch, GameLocation location, float rotation, float stretch, float alpha, float blur)
        {
            var viewport = Game1.viewport;
            int tileX0 = viewport.X / 64 - 3, tileX1 = (viewport.X + viewport.Width) / 64 + 3;
            int tileY0 = viewport.Y / 64 - 3, tileY1 = (viewport.Y + viewport.Height) / 64 + 8; // extra bottom margin for tall trees
            if (_bakeWholeMap && location.map?.Layers.Count > 0)
            {
                // The arrival enumeration, in bake mode, walks the whole map rather than the
                // screen: every sprite the map holds is baked under the warp fade, so walking
                // never meets a burst of first-sight bakes. See RunSceneBakes.
                tileX0 = 0; tileY0 = 0;
                tileX1 = location.map.Layers[0].LayerWidth - 1;
                tileY1 = location.map.Layers[0].LayerHeight - 1;
            }

            RenderPipeline? steps = RenderPipeline.DrawingScreen;
            long step = RenderPipeline.ChainStepBegin();
            CastTerrainFeatureShadows(spriteBatch, location, rotation, stretch, alpha, blur, tileX0, tileX1, tileY0, tileY1);
            steps?.ChainStepEnd(RenderPipeline.ChainStep.ShadowTerrain, step);
            step = RenderPipeline.ChainStepBegin();
            CastLargeTerrainShadows(spriteBatch, location, rotation, stretch, alpha, blur, tileX0, tileX1, tileY0, tileY1);

            // What an EVENT stops drawing. Trees, bushes, crops and large terrain features are drawn
            // through the whole cutscene, but ground objects and furniture are not, so casting for
            // them left shadows lying on bare ground with nothing above them (reported at a beach
            // cutscene). Each test below is GameLocation.draw's own, and they are all different from
            // each other, which is why they are three flags and not one:
            //   objects    (!eventUp || currentEvent.showGroundObjects)
            //   furniture  (!eventUp || Farm || FarmHouse)
            //   clumps     only the Woods is gated, and by showGroundObjects
            bool eventUp = Game1.eventUp;
            bool showGround = location.currentEvent != null && location.currentEvent.showGroundObjects;
            bool objectsDrawn = !eventUp || showGround;
            bool furnitureDrawn = !eventUp || location is Farm || location is StardewValley.Locations.FarmHouse;
            bool clumpsDrawn = !(location is StardewValley.Locations.Woods && eventUp && !showGround);

            if (clumpsDrawn)
                CastResourceClumpShadows(spriteBatch, location, rotation, stretch, alpha, blur, tileX0, tileX1, tileY0, tileY1);
            steps?.ChainStepEnd(RenderPipeline.ChainStep.ShadowClumps, step);
            step = RenderPipeline.ChainStepBegin();
            if (objectsDrawn)
                CastPlacedObjectShadows(spriteBatch, location, rotation, stretch, alpha, blur, tileX0, tileX1, tileY0, tileY1);
            steps?.ChainStepEnd(RenderPipeline.ChainStep.ShadowPlaced, step);
            step = RenderPipeline.ChainStepBegin();
            if (furnitureDrawn)
                CastFurnitureShadows(spriteBatch, location, rotation, stretch, alpha, blur, tileX0, tileX1, tileY0, tileY1);
            CastCritterShadows(spriteBatch, location, rotation, stretch, alpha, blur, tileX0, tileX1, tileY0, tileY1);
            steps?.ChainStepEnd(RenderPipeline.ChainStep.ShadowFurnitureCritters, step);
            step = RenderPipeline.ChainStepBegin();

            // Map-drawn props (street lamps, signs, poles…) aren't entities at all — they're tile
            // columns painted on the map. Cast their shadow from the actual tile art.
            DrawTilePropShadows(spriteBatch, location, rotation, stretch, alpha, blur, tileX0, tileX1, tileY0, tileY1);
            steps?.ChainStepEnd(RenderPipeline.ChainStep.ShadowTileProps, step);

            // Building shadows via the sprite-lean path stay DISABLED (leaning a whole-building
            // sprite projects it up over itself). Their real ground projection is done separately
            // in DrawHeightShadows using Height Framework data — see DrawSunShadows.
        }

        /// <summary>Trees, fruit trees, bushes, crops and grass: the tile-keyed terrain features, looked up
        /// over the on-screen range rather than walked in full.</summary>
        private void CastTerrainFeatureShadows(SpriteBatch spriteBatch, GameLocation location, float rotation, float stretch, float alpha,
            float blur, int tileX0, int tileX1, int tileY0, int tileY1)
        {
            // Scan the ON-SCREEN tile range and look each tile up, instead of enumerating EVERY
            // terrain feature in the location and culling per item: a mature farm has thousands of
            // crops, so the old full walk was O(all crops) ×2 passes ×60 fps. terrainFeatures is a
            // tile-keyed dictionary, so a viewport-bounded lookup is O(visible tiles) and flat as
            // the farm fills in.
            var terrainFeatures = location.terrainFeatures;
            for (int featureTileY = tileY0; featureTileY <= tileY1; featureTileY++)
            for (int featureTileX = tileX0; featureTileX <= tileX1; featureTileX++)
            {
                Vector2 tile = new(featureTileX, featureTileY);
                if (!terrainFeatures.TryGetValue(tile, out var feature))
                    continue;
                switch (feature)
                {
                    // Tall sprites swing away from their base under the full character lean
                    // (the canopy shadow detaches from the trunk) — damp the lean for them.
                    // Trees are tall → damp the lean so the canopy shadow stays rooted at the
                    // trunk (its vanilla contact blob is kept to fill the base). Bushes are
                    // short → full lean, matching the character direction, blob suppressed.
                    // The game's own gate: a tree being chopped is a stump AND falling, and it is
                    // drawn whole for the length of that fall, so a canopy shadow that stops at
                    // the axe stroke leaves the toppling tree casting a sapling's stub.
                    case Tree tree when tree.growthStage.Value >= 5 && (!tree.stump.Value || tree.falling.Value) && tree.texture?.Value != null && KindCasts(ShadowKind.Trees):
                        DrawTreeShadow(spriteBatch, tree, tile, LeanOf(rotation, ShadowKind.Trees), LengthOf(stretch, ShadowKind.Trees), alpha,
                            SoftnessOf(blur, ShadowKind.Trees));
                        break;
                    // Everything else the game still DRAWS as a tree: seeds, sprouts, saplings,
                    // bush-stage growth and stumps. They are short, so they take the full lean a
                    // bush does rather than the damped canopy lean above.
                    case Tree small when small.texture?.Value != null && KindCasts(ShadowKind.SmallTrees):
                        DrawSmallTreeShadow(spriteBatch, small, tile, LeanOf(rotation, ShadowKind.SmallTrees), LengthOf(stretch, ShadowKind.SmallTrees), alpha,
                            SoftnessOf(blur, ShadowKind.SmallTrees));
                        break;
                    case FruitTree fruitTree when fruitTree.growthStage.Value >= 4 && (!fruitTree.stump.Value || fruitTree.falling.Value) && fruitTree.texture != null && KindCasts(ShadowKind.Trees):
                        DrawFruitTreeShadow(spriteBatch, fruitTree, tile, LeanOf(rotation, ShadowKind.Trees), LengthOf(stretch, ShadowKind.Trees), alpha,
                            SoftnessOf(blur, ShadowKind.Trees));
                        break;
                    // A fruit tree still growing (stages 0 to 3) is short, so it takes the full
                    // lean a bush and a wild sapling take.
                    case FruitTree sapling when sapling.growthStage.Value < 4 && sapling.texture != null && KindCasts(ShadowKind.SmallTrees):
                        DrawFruitTreeSaplingShadow(spriteBatch, sapling, tile, LeanOf(rotation, ShadowKind.SmallTrees), LengthOf(stretch, ShadowKind.SmallTrees), alpha,
                            SoftnessOf(blur, ShadowKind.SmallTrees));
                        break;
                    case Bush bush when KindCasts(ShadowKind.Bushes):
                        DrawBushShadow(spriteBatch, bush, LeanOf(rotation, ShadowKind.Bushes), LengthOf(stretch, ShadowKind.Bushes), alpha,
                            SoftnessOf(blur, ShadowKind.Bushes));
                        break;
                    // DEAD crops cast too. They were excluded, and a withered plant is still a
                    // plant standing on the soil: the game keeps drawing it, from art it keeps
                    // current, until someone scythes it. A field the player let die read as
                    // painted onto the ground while the scarecrow two tiles away stood on it,
                    // which is how it was reported - "the little plants have no shadow", with a
                    // picture of a dead crop row. Nothing else here needed changing: the crop
                    // keeps its texture, its source rect, its draw position and its flip through
                    // dying, so the same call handles it.
                    case HoeDirt { crop: { } crop } when !crop.forageCrop.Value && !crop.IsErrorCrop() && KindCasts(ShadowKind.Crops):
                        DrawCropShadow(spriteBatch, crop, tile, LeanOf(rotation, ShadowKind.Crops), LengthOf(stretch, ShadowKind.Crops), alpha,
                            SoftnessOf(blur, ShadowKind.Crops));
                        break;
                    // Grass. It stands on the ground like everything else here and was the only
                    // thing on a meadow not casting, which reads as the grass being printed on the
                    // dirt while the fence beside it stands on it.
                    case StardewValley.TerrainFeatures.Grass grass when grass.texture?.Value != null && KindCasts(ShadowKind.Grass):
                        DrawGrassShadow(spriteBatch, grass, tile, LeanOf(rotation, ShadowKind.Grass), LengthOf(stretch, ShadowKind.Grass), alpha,
                            SoftnessOf(blur, ShadowKind.Grass));
                        break;
                }
            }
        }

        /// <summary>The decorative bushes a map places, which live in their own list rather than the
        /// tile-keyed one.</summary>
        private void CastLargeTerrainShadows(SpriteBatch spriteBatch, GameLocation location, float rotation, float stretch, float alpha,
            float blur, int tileX0, int tileX1, int tileY0, int tileY1)
        {
            foreach (var largeFeature in location.largeTerrainFeatures)
            {
                Vector2 featureTile = largeFeature?.Tile ?? Vector2.Zero;
                if (largeFeature == null || featureTile.X < tileX0 || featureTile.X > tileX1 || featureTile.Y < tileY0 || featureTile.Y > tileY1)
                    continue;
                if (largeFeature is Bush bush && KindCasts(ShadowKind.Bushes))
                    DrawBushShadow(spriteBatch, bush, LeanOf(rotation, ShadowKind.Bushes), LengthOf(stretch, ShadowKind.Bushes), alpha,
                        SoftnessOf(blur, ShadowKind.Bushes));
            }
        }

        /// <summary>Boulders, stumps and logs.</summary>
        private void CastResourceClumpShadows(SpriteBatch spriteBatch, GameLocation location, float rotation, float stretch, float alpha,
            float blur, int tileX0, int tileX1, int tileY0, int tileY1)
        {
            foreach (ResourceClump clump in location.resourceClumps)
            {
                if (clump == null)
                    continue;
                Vector2 tile = clump.Tile;
                if (tile.X < tileX0 || tile.X > tileX1 || tile.Y < tileY0 || tile.Y > tileY1)
                    continue;
                DrawResourceClumpShadow(spriteBatch, clump, rotation, stretch, alpha, blur);
            }
        }

        /// <summary>Placed objects: machines, fences, torches, decor and forage, each through the caster
        /// that suits how the game draws it.</summary>
        private void CastPlacedObjectShadows(SpriteBatch spriteBatch, GameLocation location, float rotation, float stretch, float alpha,
            float blur, int tileX0, int tileX1, int tileY0, int tileY1)
        {
            // Every caster in here is the Objects kind, so its dial being at zero skips the walk
            // rather than each draw inside it.
            if (!KindCasts(ShadowKind.Objects))
                return;
            // Same viewport-bounded lookup for placed objects (machines, fences, decor): objects is
            // tile-keyed too, so we never walk the whole placed-object set to find the on-screen few.
            var placedObjects = location.objects;
            for (int obY = tileY0; obY <= tileY1; obY++)
            for (int obX = tileX0; obX <= tileX1; obX++)
            {
                Vector2 tile = new(obX, obY);
                if (!placedObjects.TryGetValue(tile, out SObject placedObject) || placedObject == null || placedObject.isTemporarilyInvisible)
                    continue;
                // showGroundObjects is only the first gate. Object.draw has a SECOND one: during an
                // event, a small object standing where a character walks is not drawn at all
                // (`!Game1.CurrentEvent.isTileWalkedOn(x, y)`), so the scene does not have items
                // poking through it. A clam two tiles along the row Sam walks at Squid Fest is
                // hidden by that rule, and its shadow was the mark left lying on empty snow.
                // Craftables are exempt in the game's code, so they are exempt here too.
                if (!placedObject.bigCraftable.Value && Game1.eventUp
                    && (Game1.CurrentEvent?.isTileWalkedOn(obX, obY) ?? false))
                    continue;
                // A CRAB POT floats. The generic caster below draws the item's INVENTORY sprite
                // anchored to the tile's ground line, and a pot is drawn a tile higher than that,
                // from different art, bobbing on the swell — so its shadow came out the wrong
                // shape in the wrong place, sitting on open water beside the pot. Nothing
                // floating should throw a hard leaning silhouette onto the surface anyway.
                if (placedObject is StardewValley.Objects.CrabPot)
                    continue;
                bool isFence = placedObject is Fence;
                if (isFence && _fenceShadowPresence <= 0.004f)
                    continue;
                if (placedObject.bigCraftable.Value)
                {
                    if (placedObject.Fragility == 2)
                        continue;
                    // A keg or a machine stands on the ground at its own height, so it takes the
                    // same sun a person does unless ShadowLengthObjects is turned down.
                    DrawBigCraftableShadow(spriteBatch, placedObject, tile, LeanOf(rotation, ShadowKind.Objects), LengthOf(stretch, ShadowKind.Objects), alpha,
                        SoftnessOf(blur, ShadowKind.Objects));
                }
                else if (placedObject.IsSpawnedObject)
                {
                    // Small forage lying on the ground (beach shells, mushrooms, coral…). Short,
                    // strongly-damped shadow.
                    DrawSmallObjectShadow(spriteBatch, placedObject, tile, LeanOf(rotation, ShadowKind.Objects), LengthOf(stretch, ShadowKind.Objects), alpha,
                        SoftnessOf(blur, ShadowKind.Objects));
                }
                else if (!PassableByKind(placedObject) && placedObject.QualifiedItemId != "(O)590" && placedObject.QualifiedItemId != "(O)SeedSpot")
                {
                    // Everything else that stands on its tile (fences, signs, torches, kegs-as-object,
                    // decor…) gets a real leaning silhouette too — drawn generically from the item's
                    // own sprite via ItemRegistry, so no per-type method is needed. Skip flat passable
                    // items and the ground-mark spots (artifact / seed) that shouldn't cast.
                    DrawGenericObjectShadow(spriteBatch, placedObject, tile, LeanOf(rotation, ShadowKind.Objects), LengthOf(stretch, ShadowKind.Objects),
                        isFence ? alpha * _fenceShadowPresence : alpha, SoftnessOf(blur, ShadowKind.Objects));
                }
            }
        }

        /// <summary>
        /// Whether a placed object is one you walk over, asked once per kind and kept.
        /// </summary>
        /// <remarks>The game answers it from the item's id alone (a hidden object is handled
        /// before this is asked), but other mods patch the question, and Passable Crops builds new
        /// delegates every time it is asked: asked for every weed and stone on screen every frame,
        /// that was 12 MB a second of garbage on a farm, measured with dotnet-trace on 25/9. Kept
        /// with the item art, so it starts over with the season.</remarks>
        private bool PassableByKind(SObject placedObject)
        {
            string id = placedObject.QualifiedItemId;
            if (id == null)
                return placedObject.isPassable();
            if (!_passableByKind.TryGetValue(id, out bool passable))
            {
                passable = placedObject.isPassable();
                _passableByKind[id] = passable;
            }
            return passable;
        }

        private readonly System.Collections.Generic.Dictionary<string, bool> _passableByKind = [];

        /// <summary>Furniture, minus the kinds that hang on a wall or lie flat on the floor.</summary>
        private void CastFurnitureShadows(SpriteBatch spriteBatch, GameLocation location, float rotation, float stretch, float alpha,
            float blur, int tileX0, int tileX1, int tileY0, int tileY1)
        {
            foreach (Furniture furniture in location.furniture)
            {
                if (furniture == null || furniture.isTemporarilyInvisible)
                    continue;
                int type = furniture.furniture_type.Value;
                // Skip rugs (12) and wall-mounted furniture (6 window, 13 wall, 17 painting).
                if (type is 12 or 6 or 13 or 17)
                    continue;
                Vector2 tile = furniture.TileLocation;
                if (tile.X < tileX0 || tile.X > tileX1 || tile.Y < tileY0 || tile.Y > tileY1)
                    continue;
                DrawFurnitureShadow(spriteBatch, furniture, type, rotation, stretch, alpha, blur);
            }
        }

        /// <summary>Critters, fading with flight height exactly as their vanilla blob does.</summary>
        private void CastCritterShadows(SpriteBatch spriteBatch, GameLocation location, float rotation, float stretch, float alpha,
            float blur, int tileX0, int tileX1, int tileY0, int tileY1)
        {
            // Critters (birds, squirrels, butterflies, bunnies…) — replace their vanilla blob with
            // the same leaning silhouette as everything else, faded out with flight height exactly
            // like the vanilla blob so airborne critters keep a faint grounded shadow.
            var critters = location.critters;
            if (critters != null)
            {
                foreach (var critter in critters)
                {
                    if (critter == null || critter is StardewValley.BellsAndWhistles.Cloud || critter.sprite?.Texture == null)
                        continue;
                    float flightFraction = Math.Min(1f, Math.Abs((critter.yJumpOffset + critter.yOffset) / 64f));
                    float critterAlpha = alpha * (1f - flightFraction);
                    if (!_isBakingObjects && critterAlpha <= 0.02f)
                        continue;
                    Vector2 worldPosition = critter.position;
                    // Squirrel.draw sits a full tile LOWER than the base Critter convention
                    // (sprite offset −64 vs −128; its vanilla blob is at position+60) — match
                    // it or the shadow floats a tile above the squirrel.
                    if (critter is StardewValley.BellsAndWhistles.Squirrel)
                        worldPosition.Y += 60f;
                    int critterTileX = (int)(worldPosition.X / 64f), critterTileY = (int)(worldPosition.Y / 64f);
                    if (critterTileX < tileX0 || critterTileX > tileX1 || critterTileY < tileY0 || critterTileY > tileY1)
                        continue;
                    Rectangle sourceRect = critter.sprite.SourceRect;
                    Vector2 feet = Game1.GlobalToLocal(Game1.viewport, worldPosition + new Vector2(0f, -2f));
                    // A critter in the air: its shadow leaves it along the light (see LiftShift).
                    // The creatures' own dials reach the critters too: a rat is a creature to the player.
                    float critterStretch = LengthCap(stretch, 0.45f) * _creatureLength;
                    feet += LiftShift(Math.Max(0f, -(critter.yJumpOffset + critter.yOffset)), rotation, critterStretch);
                    float depth = MathHelper.Clamp((worldPosition.Y - 1f) / 10000f, 0f, 1f);
                    EmitObject(spriteBatch, critter.sprite.Texture, sourceRect, feet, new Vector2(sourceRect.Width / 2f, sourceRect.Height),
                        critterAlpha, rotation, critterStretch, depth, blur * _creatureSoftness, ObjectHeadFade,
                        critter.flip ? SpriteEffects.FlipHorizontally : SpriteEffects.None);
                }
            }
        }


        /// <summary>
        /// Generic silhouette for ANY tile-placed object, drawn from the item's own sprite
        /// (ItemRegistry) — the type-agnostic caster that means we don't hand-write a method per
        /// object kind. Anchored bottom-centre at the tile's ground line; height comes from the
        /// sprite itself, so a 16- or 32-tall item both sit right.
        /// </summary>
        private void DrawGenericObjectShadow(SpriteBatch spriteBatch, SObject placedObject, Vector2 tile, float rotation, float stretch, float alpha, float blur)
        {
            if (!TryItemArt(placedObject.QualifiedItemId, out Texture2D texture, out Rectangle sourceRect) || sourceRect.IsEmpty)
                return;
            // Read from the art, not lifted by a guess: the six pixels this used to sit above the
            // ground line were standing in for however many empty rows the item's own sprite has.
            GroundedAnchor(texture, sourceRect, tile, out Vector2 feet, out float pivotRow);
            float depth = MathHelper.Clamp((tile.Y + 1f) * 64f / 10000f + tile.X * 1e-5f - ShadowDepthBias, 0f, 1f);
            EmitObject(spriteBatch, texture, sourceRect, feet, new Vector2(sourceRect.Width / 2f, pivotRow),
                alpha, rotation, stretch, depth, blur, ObjectHeadFade, SpriteEffects.None, GeometryOf(placedObject));
        }

        /// <summary>
        /// Where a tile-placed object's art actually meets the ground, and the row of the art that
        /// does the meeting. The game lands the art's BOTTOM EDGE on the tile's ground line, so a
        /// sprite that leaves empty rows under itself is standing that far above it.
        ///
        /// <para>
        /// The pair has to be used together. Pivoting the silhouette on the art's own foot while
        /// still anchoring at the cell's bottom line leaves the shadow starting a few pixels below
        /// the object, which is invisible while shadows lean up the screen (the near end sits
        /// behind the object) and is a strip of lit ground between an object and its shadow the
        /// moment the sun is turned round.
        /// </para>
        /// </summary>
        private void GroundedAnchor(Texture2D texture, Rectangle sourceRect, Vector2 tile,
            out Vector2 feet, out float pivotRow)
        {
            pivotRow = ArtFootRow(texture, sourceRect);
            float emptyBelow = (sourceRect.Height - pivotRow) * 4f;
            feet = Game1.GlobalToLocal(Game1.viewport,
                new Vector2(tile.X * 64f + 32f, (tile.Y + 1f) * 64f - emptyBelow));
        }

        /// <summary>What a placed object is for its shadow: a fence, a gate or a sign is a flat
        /// face standing on its edge, and everything else placed on a tile stands on a footprint.
        /// By the game's own class, so a mod's fence is a fence.</summary>
        private static ShadowGeometry GeometryOf(SObject placedObject)
            => placedObject is Fence or Sign ? ShadowGeometry.Card : ShadowGeometry.Solid;

        /// <summary>
        /// A building gets the contact pool at its footprint base AND, since 1.7.2, the shape of
        /// its own roof laid on the ground.
        ///
        /// <para>
        /// The shape is a CARD, not a solid. A solid lays its width down across the sun's
        /// direction, which is right for a tree or a person, both of which have a thickness to
        /// lie down; a building is standing walls, and rotating its width onto the ground swings
        /// the near corners BELOW the footprint line, putting a piece of the shadow in front of
        /// the building it belongs to. A card keeps the base edge on the ground line and shears
        /// only what is above it, so nothing can come out in front.
        /// </para>
        /// </summary>
        private void DrawBuildingShadow(SpriteBatch spriteBatch, Building building, float rotation, float stretch,
                                        float alpha, float blur, bool castShape)
        {
            float footprintWidth = building.tilesWide.Value * 64f;
            float baseY = (building.tileY.Value + building.tilesHigh.Value) * 64f;   // footprint bottom = ground line
            float footprintCentreX = (building.tileX.Value + building.tilesWide.Value / 2f) * 64f;
            Vector2 footprintFeet = Game1.GlobalToLocal(Game1.viewport, new Vector2(footprintCentreX, baseY - 10f));
            float depth = MathHelper.Clamp(baseY / 10000f - ShadowDepthBias, 0f, 1f);
            // The pool stays under every building whether or not it casts a shape. It is what
            // grounds the footprint, and it is the whole answer on an overcast day and at every
            // hour the sun is not casting.
            DrawContactBlob(spriteBatch, footprintFeet, footprintWidth * 0.5f * 0.85f, 24f, alpha, depth, blur);

            Texture2D? texture = null;
            try { texture = building.texture?.Value; } catch { /* a content pack can throw while loading its art */ }
            if (!castShape || texture == null || building.isUnderConstruction())
                return;
            Rectangle sourceRect = building.getSourceRect();
            if (sourceRect.Width <= 0 || sourceRect.Height <= 0)
                return;
            // The building's art is drawn with its bottom on the footprint's ground line and its
            // left edge on the footprint's left, at 4x. A barn's roof overhangs its own footprint,
            // so the silhouette has to hang from the ART's centre and not from the footprint's, or
            // a wide roof's shadow comes out shifted by half the overhang.
            float artCentreX = building.tileX.Value * 64f + sourceRect.Width * 2f;
            Vector2 feet = Game1.GlobalToLocal(Game1.viewport, new Vector2(artCentreX, baseY));
            // Ground-sorted from the building's TOP row, not its base, and the difference between
            // those two is the whole reason a building's shape could not be cast before.
            //
            // The game gives a building a sort depth BELOW its own footprint base. Hang the shadow
            // at the base and all of it lands in front of the building, laying the roof back
            // across itself, which is what got the shape refused the first time. Ground-sorting
            // from the base fixes only half: the far pieces drop behind the building, and the
            // pieces near the base keep a depth the building still cannot cover, so a band stays
            // across the porch. Measured on the farmhouse, that band survived the first sort.
            //
            // Anchored at the top row instead, every piece is below anything the building can be
            // drawn at, so none of it can land on the building. The pieces this under-states are
            // the ones lying between the base and the top, which is exactly the ground the
            // building itself is standing on and hiding.
            EmitObject(spriteBatch, texture, sourceRect, feet, new Vector2(sourceRect.Width / 2f, sourceRect.Height),
                alpha, LeanOf(rotation, ShadowKind.Buildings), LengthOf(stretch, ShadowKind.Buildings), depth,
                SoftnessOf(blur, ShadowKind.Buildings), ObjectHeadFade, SpriteEffects.None, ShadowGeometry.Card,
                groundAnchorWorldY: building.tileY.Value * 64f);
        }

        /// <summary>
        /// A tuft of grass: one shadow at the tuft's own centre, from the game's own layout
        /// (see <see cref="GrassArt"/>).
        /// <para>
        /// The centre is the mean of the blade anchors rather than the tile centre, because a tuft
        /// is up to four 15x20 sprites at jittered spots and the middle of the TILE can sit under
        /// none of them. One frame stands in for all the blades, so a whole meadow shares a handful
        /// of bakes: the source rect varies only with the weed variant and the season offset.
        /// </para>
        /// <para>
        /// The cap is the shortest of any caster here. Grass is a hand's breadth tall; a shadow the
        /// length of a fence post's would read as a shrub.
        /// </para>
        /// </summary>
        private void DrawGrassShadow(SpriteBatch spriteBatch, StardewValley.TerrainFeatures.Grass grass, Vector2 tile,
            float rotation, float stretch, float alpha, float blur)
        {
            // ONE shadow per tuft, not one per blade. The per-blade version was the single
            // largest sprite-count driver in the mod: up to four EmitObject calls per grass tile
            // put a meadow at four times the draws, four times the bake-cache keys (the cache
            // sits within a handful of slots of its cap on an ordinary profile), and four
            // times the fill - for four near-identical smudges stacked within a few pixels of
            // each other, drawn at 0.62 alpha each precisely BECAUSE stacking four of them
            // approached opaque. One silhouette at the tuft's own center, at full strength,
            // is the same dark patch for a quarter of everything.
            if (!GrassArt.TryRead(grass, out int blades, out int[] which, out int[] offsetX, out int[] offsetY))
                return;
            if (blades <= 0)
                return;
            Texture2D texture = grass.texture.Value;
            float depth = MathHelper.Clamp((tile.Y + 1f) * 64f / 10000f + tile.X * 1e-5f - ShadowDepthBias, 0f, 1f);
            // Anchor at the mean of the blade anchors, so the shadow sits where the tuft
            // actually leans rather than at the geometric tile center.
            Vector2 tuftCentre = Vector2.Zero;
            for (int i = 0; i < blades; i++)
                tuftCentre += GrassArt.BladeAt(tile, i, offsetX, offsetY);
            tuftCentre /= blades;
            EmitObject(spriteBatch, texture, GrassArt.BladeShadowSource(grass, 0, which),
                Game1.GlobalToLocal(Game1.viewport, tuftCentre), GrassArt.BladeOrigin,
                alpha, rotation, stretch, depth, blur, ObjectHeadFade, contactPool: false);
        }

        /// <summary>Small forage lying on the ground (16x16) — a short leaning silhouette to ground it.</summary>
        private void DrawSmallObjectShadow(SpriteBatch spriteBatch, SObject placedObject, Vector2 tile, float rotation, float stretch, float alpha, float blur)
        {
            if (!TryItemArt(placedObject.QualifiedItemId, out Texture2D texture, out Rectangle sourceRect))
                return;
            // Forage rests near the tile's bottom edge. How near is a property of its art, which
            // is what the twelve-pixel lift here was guessing at.
            GroundedAnchor(texture, sourceRect, tile, out Vector2 feet, out float pivotRow);
            float depth = MathHelper.Clamp((tile.Y + 1f) * 64f / 10000f + tile.X * 1e-5f - ShadowDepthBias, 0f, 1f);
            EmitObject(spriteBatch, texture, sourceRect, feet, new Vector2(sourceRect.Width / 2f, pivotRow),
                alpha, rotation, stretch, depth, blur, ObjectHeadFade, SpriteEffects.None, GeometryOf(placedObject));
        }

        /// <summary>How wide and how tall a mass of opaque Buildings art may be and still be a
        /// THING standing on the ground rather than the ground itself. A cactus, a post, a
        /// signboard, a crate are one or two tiles either way; a cliff face or a house wall is
        /// not. This is the test that opacity was standing in for, badly.</summary>
        private const int MaxPropSpan = 2;

        /// <summary>Lift the character/animal feet anchor a touch so the shadow base sits at the
        /// visual feet rather than a few px below (the bounding-box bottom overshoots).</summary>
        private const float FeetLift = BodyAnchor.FeetLift;
        /// <summary>
        /// Objects use the same strong feet→tip fade as characters: a DARK base grounds the
        /// shadow (the earlier gentle/uniform fade read as floaty — the fix was a darker base,
        /// not a flatter gradient).
        /// </summary>
        private const float ObjectHeadFade = HeadFade;

        private void DrawBigCraftableShadow(SpriteBatch spriteBatch, SObject placedObject, Vector2 tile, float rotation, float stretch, float alpha, float blur)
        {
            if (!TryItemArt(placedObject.QualifiedItemId, out Texture2D texture, out Rectangle sourceRect))
                return;
            // Where the game puts the foot. Object.draw builds a destination rectangle from
            // (x*64, y*64 - 64) that is 128 tall, so the art's bottom edge lands exactly on
            // (tile.Y + 1) * 64. The base used to be lifted 20px above that, on the theory that a
            // barrel rests a little high inside its cell, and on a tall thin thing - a lightning
            // rod, a post, a signboard - the lift is plainly a strip of lit ground between the
            // object's foot and the start of its own shadow. The silhouette is sheared and
            // squashed about its own base, so the base lands wherever this anchor is put: the
            // strip was the lift, exactly.
            //
            // Anything that really does sit high in its cell has transparent rows at the bottom of
            // its art, and the silhouette is cut from that art, so its own alpha decides where the
            // dark begins. That is what the lift was reaching for, applied to every item at once.
            //
            // Measured rather than argued: 20, 10 and 0 shot from one spot at one clock with the
            // cloud shadow turned OFF and the mod rebuilt between each. The first comparison of
            // this said 0 looked worse and it was wrong - the cloud had drifted across the rods
            // between the two frames, which darkens the ground and weakens every shadow on it.
            //
            // The 1.6 shapes keep the lift and the cell, because that pair is what every release
            // up to 1.6 drew and some players will have made their peace with it.
            // The pivot below reads the art's own foot. The anchor has to move with it or the
            // pivot is placed on the cell's bottom line while the object's foot is however many
            // empty rows above that: a strip of lit ground between the two, which only shows once
            // the shadow can point at the viewer. Half of this was fixed and half was not.
            GroundedAnchor(texture, sourceRect, tile, out Vector2 groundedFeet, out float groundedPivot);
            float lift = ClassicShadowShapes ? 20f : 0f;
            Vector2 feet = ClassicShadowShapes
                ? Game1.GlobalToLocal(Game1.viewport, new Vector2(tile.X * 64f + 32f, (tile.Y + 1f) * 64f - lift))
                : groundedFeet;
            float depth = MathHelper.Clamp(Math.Max(0f, ((tile.Y + 1f) * 64f - 24f) / 10000f) + tile.X * 1e-5f - ShadowDepthBias, 0f, 1f);
            // Pivot on the row the ART ends on, not on the cell's bottom edge. Both stand the
            // object on the ground; only this one puts the shadow's contact point where the
            // object's own base is, and the difference shows on anything that leaves empty rows
            // under itself inside its cell.
            float pivotRow = ClassicShadowShapes ? sourceRect.Height : groundedPivot;
            EmitObject(spriteBatch, texture, sourceRect, feet, new Vector2(sourceRect.Width / 2f, pivotRow),
                alpha, rotation, stretch, depth, blur);
        }

        /// <summary>
        /// Crop.draw uses a 16x32 source cell drawn at scale 4 with the game's draw-origin (8,24).
        /// For a SHADOW we pivot/anchor at the cell BOTTOM (8,32) instead — the plant's ground
        /// contact — so the lean swings the plant from its base (not its mid-stem, which read as a
        /// weird direction) and no cell rows fall below the feet (which read as "too low"). The
        /// transparent padding above young growth stages means the shadow shrinks with the plant.
        /// </summary>
        private static readonly Vector2 CropOrigin = new(8f, 32f);


        private void DrawCropShadow(SpriteBatch spriteBatch, Crop crop, Vector2 tile, float rotation, float stretch, float alpha, float blur)
        {
            Texture2D texture = crop.DrawnCropTexture;
            if (texture == null || crop.sourceRect.IsEmpty)
                return;
            // The game draws origin (8,24) at drawPosition; the cell bottom (y=32) sits at
            // drawPosition.Y + 32 ≈ the tile's bottom edge. Lift the anchor ~12px so the shadow
            // base meets the plant where it roots on the soil mound (sitting at the raw tile
            // bottom read as "too low" and left young sprouts looking detached).
            // Where the plant actually meets the soil, read from its own art by the same
            // ArtFootRow the ground-clutter path already uses. The game draws the cell's row 24 at
            // drawPosition, so row r sits (r - 24) * 4 screen pixels below it. This used to be a
            // flat 20, which is the right answer for a plant whose art ends on row 29 and wrong
            // for every other, and the error only showed once a shadow could point at the viewer:
            // while they all leant up the screen it sat BEHIND the plant, which covered it.
            float cropContactRow = ArtFootRow(texture, crop.sourceRect);
            Vector2 feet = Game1.GlobalToLocal(Game1.viewport,
                new Vector2(crop.drawPosition.X, crop.drawPosition.Y + (cropContactRow - 24f) * 4f));
            float depth = MathHelper.Clamp((tile.Y * 64f + 64f) / 10000f + tile.X / 100000f - ShadowDepthBias, 0f, 1f);
            // Crops are randomly mirrored (Crop.flip); match it so an asymmetric sprite's shadow
            // leans the same way its plant does instead of pointing the opposite direction.
            // RT-baked like everything else — the sprite-keyed dedup means a whole field of the
            // same crop/phase shares ONE bake, so this is cheap even with hundreds planted.
            SpriteEffects effect = crop.flip.Value ? SpriteEffects.FlipHorizontally : SpriteEffects.None;
            EmitObject(spriteBatch, texture, crop.sourceRect, feet, new Vector2(CropOrigin.X, cropContactRow),
                alpha, rotation, stretch, depth, blur, ObjectHeadFade, effect, contactPool: false);
        }

        private void DrawFurnitureShadow(SpriteBatch spriteBatch, Furniture furniture, int type, float rotation, float stretch, float alpha, float blur)
        {
            Rectangle sourceRect = furniture.sourceRect.Value;
            if (sourceRect.IsEmpty)
                return;
            // Furniture keeps its own (animated) sourceRect; only the texture resolution is cached.
            if (!TryItemArt(furniture.QualifiedItemId, out Texture2D texture, out _))
                return;
            // Anchor where the piece's own art ends, not thirty pixels above the footprint. The
            // bounding box bottom IS the sprite's ground line for floor furniture, and the thirty
            // was standing in for however many empty rows a given piece leaves under itself: right
            // for a piece with seven and wrong for the rest. While every shadow leant up the screen
            // that error sat behind the furniture; turned round it is lit ground under a cabinet.
            Rectangle box = furniture.boundingBox.Value;
            float furnitureFoot = ArtFootRow(texture, sourceRect);
            Vector2 feet = Game1.GlobalToLocal(Game1.viewport,
                new Vector2(box.Center.X, box.Bottom - (sourceRect.Height - furnitureFoot) * 4f));
            // A SEAT is the one kind of furniture a body occupies, so its shadow has to sort a
            // clear step below anything sitting on it. At box.Bottom - 8 the two depths were
            // within a rounding error of each other and the order was a coin flip: the bench's
            // own dark silhouette landed over the sitter's legs, which reads exactly like the
            // body clipping through the bench (reported for the player, and the likeliest cause
            // of the same report about NPCs). One tile of depth is plenty - the shadow still
            // draws over the ground, it just can never win against a body at the same row.
            bool seat = type is 0 or 1 or 2 or 3;   // chair / bench / couch / armchair
            float depth = MathHelper.Clamp((box.Bottom - (seat ? 72f : 8f)) / 10000f - ShadowDepthBias, 0f, 1f);
            EmitObject(spriteBatch, texture, sourceRect, feet, new Vector2(sourceRect.Width / 2f, furnitureFoot),
                alpha, rotation, stretch, depth, blur);
        }

        // ItemRegistry.GetDataOrErrorItem parses the qualified id and walks the item-data registry;
        // doing it per on-screen object ×2 passes ×60fps is wasted work when the resolved sprite is
        // static. Cache (texture, sourceRect) per QualifiedItemId, cleared when the season rolls over
        // (a few items swap art by season).
        private readonly System.Collections.Generic.Dictionary<string, (Texture2D? texture, Rectangle sourceRect)> _itemArtCache = [];
        private string _itemArtSeason = "";

        /// <summary>The row a sprite cell's art actually ENDS on, counted from the cell's top, so a
        /// shadow can be pivoted on the object's own base rather than on the cell's bottom edge.
        ///
        /// <para>A cell is a fixed box and the art inside it need not fill it: a lightning rod, a
        /// sign, a scarecrow all leave empty rows under their base. Pivoting on the cell puts the
        /// shadow's contact point in that empty space, which on the ground reads as the shadow
        /// sitting below the thing that casts it. This asks the art where it stops instead, which
        /// is the same answer the trunk seam needed earlier the same day: read the alpha, do not
        /// assume the box.</para>
        ///
        /// <para>One readback per distinct piece of art, cached for the session; a 16x32 cell is
        /// two thousand pixels. Falls back to the cell height, the old behaviour, if the texture
        /// cannot be read.</para>
        /// </summary>
        private float ArtFootRow(Texture2D texture, Rectangle sourceRect)
        {
            var key = (texture, sourceRect);
            if (_artFootRow.TryGetValue(key, out float known))
                return known;
            float foot = sourceRect.Height;
            try
            {
                if (sourceRect.Width > 0 && sourceRect.Height > 0 && !texture.IsDisposed
                    && sourceRect.Right <= texture.Width && sourceRect.Bottom <= texture.Height)
                {
                    var pixels = new Color[sourceRect.Width * sourceRect.Height];
                    SheetPixels.Read(texture, sourceRect, pixels);
                    // SOLID, not merely present. A great many sprites are drawn with their own
                    // little shadow already painted under them, or with their bottom edge faded
                    // out, and those pixels are art by any test that only asks whether something
                    // is there. Anchoring on them puts the shadow's contact point at the bottom of
                    // a shadow that is part of the picture rather than at the object's own foot,
                    // which is a few pixels of lit ground between a bin and its shadow the moment
                    // the sun is turned to face the viewer. Half opacity is the line between a
                    // thing and a whisper of a thing.
                    foot = FootRowAtLeast(pixels, sourceRect, SolidEnoughAlpha);
                    // A sprite drawn faint all over (a ghost, glass, a mod's translucent art) has
                    // no solid row at all; fall back to the old question rather than deciding it
                    // has no foot.
                    if (foot <= 0f)
                        foot = FootRowAtLeast(pixels, sourceRect, 9);
                }
            }
            catch (Exception)
            {
                foot = sourceRect.Height;
            }
            _artFootRow[key] = foot;
            return foot;
        }

        /// <summary>The lowest row of a rect carrying a pixel at least this opaque, or 0. See
        /// <see cref="ArtFootRow"/> for why "at least this opaque" and not "present".</summary>
        private static float FootRowAtLeast(Color[] pixels, Rectangle sourceRect, int alpha)
        {
            for (int row = sourceRect.Height - 1; row >= 0; row--)
                for (int column = 0; column < sourceRect.Width; column++)
                    if (pixels[row * sourceRect.Width + column].A >= alpha)
                        return row + 1;
            return 0f;
        }

        /// <summary>Where a pixel stops being the object and starts being a soft edge or a shadow
        /// the artist painted under it. Half of full.</summary>
        private const int SolidEnoughAlpha = 128;

        private readonly System.Collections.Generic.Dictionary<(Texture2D, Rectangle), float> _artFootRow = [];

        private bool TryItemArt(string qualifiedId, out Texture2D texture, out Rectangle sourceRect)
        {
            string season = Game1.currentSeason ?? "";
            if (season != _itemArtSeason) { _itemArtCache.Clear(); _passableByKind.Clear(); _itemArtSeason = season; }
            if (!_itemArtCache.TryGetValue(qualifiedId, out var itemArt))
            {
                var data = ItemRegistry.GetDataOrErrorItem(qualifiedId);
                itemArt = (data.GetTexture(), data.GetSourceRect());
                _itemArtCache[qualifiedId] = itemArt;
            }
            texture = itemArt.texture!;
            sourceRect = itemArt.sourceRect;
            return itemArt.texture != null;
        }

        // ContentManager.Load is cached but still does per-call path normalization + a
        // dictionary lookup — too much for every clump every frame. Cache per texture name.
        private readonly System.Collections.Generic.Dictionary<string, Texture2D> _textureCache = [];

        private Texture2D? LoadCached(string? name)
        {
            if (name == null)
                return Game1.objectSpriteSheet;
            if (!_textureCache.TryGetValue(name, out Texture2D? texture))
            {
                try { texture = Game1.content.Load<Texture2D>(name); }
                catch { texture = null!; }
                _textureCache[name] = texture!;
            }
            return texture;
        }

        private void DrawResourceClumpShadow(SpriteBatch spriteBatch, ResourceClump clump, float rotation, float stretch, float alpha, float blur)
        {
            Texture2D? texture = LoadCached(clump.textureName.Value);
            if (texture == null)
                return;
            Rectangle sourceRect = Game1.getSourceRectForStandardTileSheet(texture, clump.parentSheetIndex.Value, 16, 16);
            sourceRect.Width = clump.width.Value * 16;
            sourceRect.Height = clump.height.Value * 16;
            Vector2 tile = clump.Tile;
            // Clump draws top-left at tile*64, origin zero, scale 4 → sprite bottom = tile*64 +
            // src.Height*4; anchor a touch above that (ground contact of the art). The old −40
            // lift was compensation for the rotation-era corner dip — with the shear lean it just
            // sank the shadow's base behind the sprite, so the stump's cast looked partial.
            var worldFeet = new Vector2(tile.X * 64f + sourceRect.Width * 2f, tile.Y * 64f + sourceRect.Height * 4f - 14f);
            Vector2 feet = Game1.GlobalToLocal(Game1.viewport, worldFeet);
            var baseOrigin = new Vector2(sourceRect.Width / 2f, sourceRect.Height);
            float depth = MathHelper.Clamp((tile.Y + 1f) * 64f / 10000f + tile.X / 100000f - ShadowDepthBias, 0f, 1f);
            EmitObject(spriteBatch, texture, sourceRect, feet, baseOrigin, alpha, rotation, stretch, depth, blur, ObjectHeadFade);
        }

        /// <summary>How many rows at the BOTTOM of a canopy's art are empty, which is the height
        /// the trunk has to cover on its own and the point where the shared fade hands over.</summary>
        /// <remarks>
        /// A tree is drawn in two pieces and the canopy's rect stops short of the ground by
        /// however much of it the trunk art fills in. That amount is a property of the ART, not of
        /// the rect, and it differs between an oak, a palm and whatever a content pack ships, so
        /// it is read from the pixels once per rect and kept. Read through
        /// <see cref="SheetPixels"/> because a per-rect GetData reads the WHOLE sheet back off the
        /// card every time it is called, which is the cliff this project already paid for once.
        /// A refused sheet falls back to the trunk's full height, which is the behaviour that
        /// shipped before this was measured at all.
        /// </remarks>
        private int CanopyEmptyRowsAtFoot(Texture2D texture, Rectangle canopy)
        {
            var key = (texture, canopy);
            if (_canopyFootRows.TryGetValue(key, out int cached))
                return cached;
            int answer = Tree.stumpSourceRect.Height;
            Color[]? sheet = SheetPixels.WholeSheet(texture, "tree canopy foot");
            if (sheet != null && texture.Width > 0)
            {
                int rows = 0;
                for (int row = canopy.Bottom - 1; row >= canopy.Y; row--)
                {
                    bool empty = true;
                    for (int column = canopy.X; column < canopy.Right && empty; column++)
                    {
                        int index = row * texture.Width + column;
                        if (index >= 0 && index < sheet.Length && sheet[index].A > 8)
                            empty = false;
                    }
                    if (!empty)
                        break;
                    rows++;
                }
                // All empty means this is not a canopy at all; leave the trunk to carry the whole
                // shadow rather than cast nothing.
                answer = rows >= canopy.Height ? Tree.stumpSourceRect.Height : rows;
            }
            _canopyFootRows[key] = answer;
            return answer;
        }

        private readonly Dictionary<(Texture2D, Rectangle), int> _canopyFootRows = [];

        private void DrawTreeShadow(SpriteBatch spriteBatch, Tree tree, Vector2 tile, float rotation, float stretch, float alpha, float blur)
        {
            Rectangle sourceRect = TreeCanopySourceRect(tree);             // 48x96, in whichever column this tree is drawn from
            Vector2 feet = Game1.GlobalToLocal(Game1.viewport, new Vector2(tile.X * 64f + 32f, tile.Y * 64f + 64f));
            float depth = MathHelper.Clamp((tree.getBoundingBox().Bottom + 2f) / 10000f - tile.X / 1000000f - ShadowDepthBias, 0f, 1f);
            SpriteEffects effects = tree.flipped.Value ? SpriteEffects.FlipHorizontally : SpriteEffects.None;
            // THE TRUNK, first, because the canopy is only half the tree.
            //
            // Tree.draw puts the trunk on screen as its own crop - stumpSourceRect, 16x32, bottom
            // on the same line the canopy is anchored to - and the canopy rect's bottom rows are
            // empty precisely because that is where the trunk would have been. Casting the canopy
            // alone therefore threw a shadow that begins a tile and a half up the tree. A gentle
            // lean landed it close enough to the base to read as attached; the moment the lean
            // became the true one it slid clear and the shadow came away from the tree it belongs
            // to, which is what the old angle damping was really hiding.
            //
            // A shadow that starts where the wood meets the ground stays attached at any sun angle,
            // which is the honest fix rather than shortening the lean until the seam is covered.
            //
            // ONE silhouette, trunk and canopy together. Cast as two pieces they were two shadows
            // blended over each other: where the stump's ran up under the canopy's the ground was
            // darkened twice, and cutting the stump short instead left a faint patch wherever the
            // canopy art is open over the trunk. Either way the shadow read as two things joined,
            // most of all with the sun turned so shadows come forward (reported with pictures by
            // szyoda on Nexus). The two crops are drawn into one small picture of the whole tree,
            // once per tree art, and that is what casts.
            //
            // A shaken tree turns about its base, and its shadow turns with it: the game's own
            // shakeRotation, the same one the water reflection follows, composed into the
            // lay-down. Brief and damped, so the re-bakes it costs are a second's worth.
            Texture2D? wholeTree = TreeSilhouette(tree.texture.Value, sourceRect);
            if (wholeTree != null)
            {
                EmitObject(spriteBatch, wholeTree, wholeTree.Bounds, feet, new Vector2(sourceRect.Width / 2f, sourceRect.Height),
                    alpha, rotation, stretch, depth, blur, ObjectHeadFade, effects, spriteRotation: tree.shakeRotation,
                    fadeShareFromFeet: TreeCrownFadeShare(rotation, stretch), drawSway: TreeShadowSway(tile, rotation, stretch));
                DrawTreeDapples(spriteBatch, tree, tile, sourceRect, rotation, stretch, alpha);
                return;
            }
            // The first frame a tree art is seen, before the bake pass has drawn its picture.
            Rectangle trunk = Tree.stumpSourceRect;                  // (32,96,16,32)
            EmitObject(spriteBatch, tree.texture.Value, trunk, feet, new Vector2(trunk.Width / 2f, trunk.Height),
                alpha, rotation, stretch, depth, blur, ObjectHeadFade, effects, spriteRotation: tree.shakeRotation,
                fadeShareFromFeet: trunk.Height / (float)sourceRect.Height);
            // Tree canopy draws with origin (24, 96); fade about the trunk base.
            EmitObject(spriteBatch, tree.texture.Value, sourceRect, feet, new Vector2(24f, 96f),
                alpha, rotation, stretch, depth, blur, ObjectHeadFade, effects, spriteRotation: tree.shakeRotation);
            DrawTreeDapples(spriteBatch, tree, tile, sourceRect, rotation, stretch, alpha);
        }

        /// <summary>How much of the feet-to-tip fade a grown tree's shadow takes (ModConfig.TreeShadowCrownTowardCamera).
        /// Every shadow fades toward its tip, which hides nothing while the shadow runs up the
        /// screen behind the tree. Turned so it comes down toward the camera, the crown's part is
        /// in plain sight at about a tenth of the trunk's strength and the tree reads as cut off at
        /// the top (HanzCagarion, 2.5.0). The more the shadow comes forward the less of the fade
        /// it takes: straight down, the whole tree takes the bottom third of the ramp, so the crown
        /// keeps about half its strength.</summary>
        private float TreeCrownFadeShare(float rotation, float stretch)
        {
            if (!_treeCrownTowardCamera)
                return 1f;
            ShadowProjection projection = ShadowProjection.ForSolid(rotation, stretch, _groundForeshortening);
            float length = (float)Math.Sqrt(projection.AlongX * projection.AlongX + projection.AlongY * projection.AlongY);
            float towardCamera = length > 1e-4f ? MathHelper.Clamp(projection.AlongY / length, 0f, 1f) : 0f;
            return MathHelper.Lerp(1f, 0.35f, towardCamera);
        }
        /// <summary>The switch, read once per frame with the other kind tuning (CaptureKindTuning).</summary>
        private bool _treeCrownTowardCamera;

        /// <summary>The wind's lean of a grown tree (FoliageSway), carried into its shadow. The
        /// crown tips sideways about its base, so the shadow's crown slides sideways the same
        /// distance: turned about the feet, by as much as that slide is across the shadow. A
        /// shadow running up the screen hides its crown behind the tree, which is why this was
        /// never seen; turned to come forward, the crown swayed and its shadow stood still.
        /// Drawn as a turn of the bake, never baked: the lean changes every frame and is
        /// different for every tree, while one bake serves every tree of a kind.</summary>
        private float TreeShadowSway(Vector2 tile, float rotation, float stretch)
        {
            if (!_treeCrownTowardCamera)
                return 0f;
            float tilt = FoliageSway.TiltAt(tile.X + 0.5f, tile.Y + 1f);
            if (tilt == 0f)
                return 0f;
            ShadowProjection projection = ShadowProjection.ForSolid(rotation, stretch, _groundForeshortening);
            float lengthPerHeight = (float)Math.Sqrt(projection.AlongX * projection.AlongX + projection.AlongY * projection.AlongY);
            if (lengthPerHeight < 1e-3f)
                return 0f;
            return MathHelper.Clamp(-tilt * projection.AlongY / (lengthPerHeight * lengthPerHeight), -0.6f, 0.6f);
        }

        /// <summary>A grown tree's trunk and canopy drawn together into one picture the canopy's size,
        /// by tree art. Made in the bake pass, where render targets may be switched; asked for from
        /// the draw pass, which only notes the want.</summary>
        private readonly Dictionary<(Texture2D Sheet, Rectangle Canopy), RenderTarget2D> _treeSilhouettes = [];
        private readonly HashSet<(Texture2D Sheet, Rectangle Canopy)> _treeSilhouettesWanted = [];

        private Texture2D? TreeSilhouette(Texture2D sheet, Rectangle canopy)
        {
            var key = (sheet, canopy);
            if (_treeSilhouettes.TryGetValue(key, out RenderTarget2D? made) && !made.IsDisposed && !made.IsContentLost)
                return made;
            if (_isBakingObjects && _objectGraphicsDevice != null)
                return MakeTreeSilhouette(_objectGraphicsDevice, key);
            _treeSilhouettesWanted.Add(key);
            return null;
        }

        /// <summary>Make the tree pictures the draw pass asked for. Called from the bake pass.</summary>
        private void MakeWantedTreeSilhouettes(GraphicsDevice graphicsDevice)
        {
            if (_treeSilhouettesWanted.Count == 0)
                return;
            foreach (var key in _treeSilhouettesWanted)
                MakeTreeSilhouette(graphicsDevice, key);
            _treeSilhouettesWanted.Clear();
        }

        private RenderTarget2D? MakeTreeSilhouette(GraphicsDevice graphicsDevice, (Texture2D Sheet, Rectangle Canopy) key)
        {
            if (key.Sheet.IsDisposed || key.Canopy.IsEmpty)
                return null;
            if (_treeSilhouettes.TryGetValue(key, out RenderTarget2D? stale))
                try { stale.Dispose(); } catch { }
            Rectangle trunk = Tree.stumpSourceRect;
            // Kept across frames, so PreserveContents (a discarded target is garbage on its next bind).
            var picture = VramTally.Track(new RenderTarget2D(graphicsDevice, key.Canopy.Width, key.Canopy.Height, false,
                SurfaceFormat.Color, DepthFormat.None, 0, RenderTargetUsage.PreserveContents), "tree shadow silhouettes");
            graphicsDevice.SetRenderTarget(picture);
            graphicsDevice.Clear(Color.Transparent);
            _renderTargetSpriteBatch!.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, SamplerState.PointClamp);
            // Tree.draw hangs both crops from the same point, the canopy's bottom centre: the stump
            // from its own bottom centre, so it sits centred on the canopy's bottom edge.
            _renderTargetSpriteBatch.Draw(key.Sheet, new Vector2((key.Canopy.Width - trunk.Width) / 2f, key.Canopy.Height - trunk.Height), trunk, Color.White);
            _renderTargetSpriteBatch.Draw(key.Sheet, Vector2.Zero, key.Canopy, Color.White);
            _renderTargetSpriteBatch.End();
            _treeSilhouettes[key] = picture;
            return picture;
        }

        /// <summary>Drop the tree pictures (art reloaded, or the bake memory released while idle).</summary>
        private int ForgetTreeSilhouettes(bool onlyReloaded)
        {
            var gone = new List<(Texture2D, Rectangle)>();
            foreach (var entry in _treeSilhouettes)
                if (!onlyReloaded || ArtReloads.WasReloaded(entry.Key.Sheet))
                    gone.Add(entry.Key);
            foreach (var key in gone)
            {
                try { _treeSilhouettes[key].Dispose(); } catch { }
                _treeSilhouettes.Remove(key);
            }
            return gone.Count;
        }

        /// <summary>
        /// A tree the game does NOT draw as a grown canopy: seed, sprout, sapling, bush-stage
        /// growth, or a stump. There is no stage threshold here on purpose — growth stage was never
        /// the question. It only ever stood in for "is this the 48x96 canopy rect", and a desert
        /// palm reports stage 18 while a stage-2 palm is still a real object standing on real sand.
        /// Anything the game draws gets a shadow; the stage only picks WHICH art to cast from.
        /// </summary>
        private void DrawSmallTreeShadow(SpriteBatch spriteBatch, Tree tree, Vector2 tile, float rotation, float stretch, float alpha, float blur)
        {
            // Tree.draw's own rects for the pre-canopy stages, on the shared tree sheet.
            Rectangle sourceRect = tree.stump.Value
                ? new Rectangle(32, 96, 16, 32)
                : tree.growthStage.Value switch
                {
                    0 => new Rectangle(32, 128, 16, 16),   // seed
                    1 => new Rectangle(0, 128, 16, 16),    // sprout
                    2 => new Rectangle(16, 128, 16, 16),   // sapling
                    _ => new Rectangle(0, 96, 16, 32),     // bush stage (3-4)
                };
            // Anchor the sprite's BOTTOM at the tile's bottom edge rather than reproducing
            // vanilla's pin/origin pair per stage: a shadow belongs where the art meets the
            // ground, and deriving that from the tile is what keeps every stage consistent
            // (the same reasoning as the bush anchor above).
            Vector2 feet = Game1.GlobalToLocal(Game1.viewport, new Vector2(tile.X * 64f + 32f, (tile.Y + 1) * 64f));
            float depth = MathHelper.Clamp((tree.getBoundingBox().Bottom + 2f) / 10000f - tile.X / 1000000f - ShadowDepthBias, 0f, 1f);
            SpriteEffects effect = tree.flipped.Value ? SpriteEffects.FlipHorizontally : SpriteEffects.None;
            EmitObject(spriteBatch, tree.texture.Value, sourceRect, feet, new Vector2(sourceRect.Width / 2f, sourceRect.Height),
                alpha, rotation, stretch, depth, blur, ObjectHeadFade, effect);
        }

        /// <summary>
        /// A fruit tree the game still draws as a sapling, stages 0 to 3. It cast nothing here, and
        /// the game paints no blob under it either, so a young orchard stood on a lit lawn with no
        /// shadow at all beside a wild sapling that had one. FruitTree.draw's own rects, 48x80 per
        /// stage, hung from the point FruitTree.draw hangs them from: bottom-centre at
        /// (tile*64 + 32, tile*64 + 48), shifted by the same sine of the tile column the game
        /// shifts the sapling by, so the shadow stands where the sapling does.
        /// </summary>
        private void DrawFruitTreeSaplingShadow(SpriteBatch spriteBatch, FruitTree sapling, Vector2 tile, float rotation, float stretch, float alpha, float blur)
        {
            int row = sapling.GetSpriteRowNumber();
            int column = sapling.growthStage.Value switch { 0 => 0, 1 => 48, 2 => 96, _ => 144 };
            var sourceRect = new Rectangle(column, row * 5 * 16, 48, 80);
            float sway = (float)Math.Max(-8.0, Math.Min(64.0, Math.Sin((double)(tile.X * 200f) / (Math.PI * 2.0)) * -16.0)) / 2f;
            Vector2 feet = Game1.GlobalToLocal(Game1.viewport, new Vector2(tile.X * 64f + 32f + sway, tile.Y * 64f + 48f + sway));
            float depth = MathHelper.Clamp(sapling.getBoundingBox().Bottom / 10000f - tile.X / 1000000f - ShadowDepthBias, 0f, 1f);
            SpriteEffects effects = sapling.flipped.Value ? SpriteEffects.FlipHorizontally : SpriteEffects.None;
            EmitObject(spriteBatch, sapling.texture, sourceRect, feet, new Vector2(24f, 80f),
                alpha, rotation, stretch, depth, blur, ObjectHeadFade, effects);
        }

        private void DrawFruitTreeShadow(SpriteBatch spriteBatch, FruitTree fruitTree, Vector2 tile, float rotation, float stretch, float alpha, float blur)
        {
            // Mature fruit-tree canopy (FruitTree.draw): 48x64 foliage rect, drawn at
            // (tile*64 + 32, tile*64 + 64) with origin (24, 80).
            int season = Game1.GetSeasonIndexForLocation(fruitTree.Location);
            int row = fruitTree.GetSpriteRowNumber();
            var sourceRect = new Rectangle((12 + season * 3) * 16, row * 5 * 16, 48, 64);
            Vector2 feet = Game1.GlobalToLocal(Game1.viewport, new Vector2(tile.X * 64f + 32f, tile.Y * 64f + 64f));
            float depth = MathHelper.Clamp(fruitTree.getBoundingBox().Bottom / 10000f - tile.X / 1000000f - ShadowDepthBias, 0f, 1f);
            SpriteEffects effects = fruitTree.flipped.Value ? SpriteEffects.FlipHorizontally : SpriteEffects.None;
            // Its trunk is a separate crop too (FruitTree.draw: 48x32 at x=384, origin (24,32)),
            // and it was missing for the same reason and with the same result.
            EmitObject(spriteBatch, fruitTree.texture, new Rectangle(384, row * 5 * 16 + 48, 48, 32), feet,
                new Vector2(24f, 32f), alpha, rotation, stretch, depth, blur, ObjectHeadFade, effects,
                spriteRotation: fruitTree.shakeRotation);
            EmitObject(spriteBatch, fruitTree.texture, sourceRect, feet, new Vector2(24f, 80f),
                alpha, rotation, stretch, depth, blur, ObjectHeadFade, effects, spriteRotation: fruitTree.shakeRotation);
        }

        private void DrawBushShadow(SpriteBatch spriteBatch, Bush bush, float rotation, float stretch, float alpha, float blur)
        {
            Rectangle sourceRect = bush.sourceRect.Value;
            if (sourceRect.IsEmpty)
                return;
            Vector2 tile = bush.Tile;
            // Bush.draw pins source (originX,32) at a point whose NET effect (for every size:
            // small/medium/large/tea/walnut) is: sprite bottom-centre = (tile.X*64 + (eff+1)*32,
            // (tile.Y+1)*64). Anchoring at the pin itself (old code) floated 48-tall bushes' shadow
            // a full tile above the ground AND clipped the sprite's bottom rows out of the bake —
            // that was the faint/short bush shadow. Anchor at the true bottom instead.
            int effectiveSize = bush.size.Value switch { 3 => 0, 4 => 1, _ => bush.size.Value };
            var worldFeet = new Vector2(tile.X * 64f + (effectiveSize + 1) * 32f, (tile.Y + 1) * 64f - 8f);
            Vector2 feet = Game1.GlobalToLocal(Game1.viewport, worldFeet);
            var baseOrigin = new Vector2(sourceRect.Width / 2f, sourceRect.Height);
            float depth = MathHelper.Clamp((bush.getBoundingBox().Center.Y + 48f) / 10000f - tile.X / 1000000f - ShadowDepthBias, 0f, 1f);
            SpriteEffects effect = bush.flipped.Value ? SpriteEffects.FlipHorizontally : SpriteEffects.None;
            EmitObject(spriteBatch, Bush.texture.Value, sourceRect, feet, baseOrigin,
                alpha, rotation, stretch, depth, blur, ObjectHeadFade, effect);
        }

        private void DrawPlayerShadow(SpriteBatch spriteBatch, GameLocation location, float rotation, float stretch, float alpha, float blur)
        {
            // Seated: _playerReady is deliberately false (the silhouette's anchor cannot
            // describe a sitter), so without a pool here sitting down silently REMOVES the
            // player's shadow — the sun path has no ambient blob to fall back on. Same
            // grounding pool the seated NPCs get, at the position the game actually drew us.
            // Offset away from their box (the bus, an event pose): the silhouette's anchor cannot
            // describe that, so the player takes the same grounding pool a seated NPC gets. A
            // farmer on a chair is NOT offset (see IsSeated) and keeps the silhouette below.
            Farmer player = Game1.player;
            if (player != null && player.currentLocation == location && IsSeated(player))
            {
                if (!player.swimming.Value && !player.isRidingHorse())
                    DrawContactBlob(spriteBatch, SeatedAnchor(player), 20f, 10f, alpha * 0.8f, SeatedDepth(player), blur);
                return;
            }
            if (!_playerReady || _playerRenderTarget == null)
                return;

            Farmer who = Game1.player;
            Vector2 feet = Game1.GlobalToLocal(Game1.viewport,
                new Vector2(who.GetBoundingBox().Center.X, who.GetBoundingBox().Bottom - FeetLift - FarmerFeetRaise));
            float lift = BodyLift(who);
            Vector2 castFeet = feet + LiftShift(lift, rotation, stretch);
            alpha *= LiftFade(lift);
            // The grounding pool, when the dial asks for one (see DrawPeoplePoolUnder): drawn
            // whether the cast comes from the patch or from the strips below.
            DrawPeoplePoolUnder(spriteBatch, feet, 22f, alpha, MathHelper.Clamp(who.StandingPixel.Y / 10000f - ShadowDepthBias, 0f, 1f), blur);
            // The patch, when it was composed this frame, already holds this cast cut by the map.
            if (DrawPlayerPatch(spriteBatch))
                return;
            // Laid down by the sun already (see LayDownPlayerSun): the skew is in the pixels and
            // the soft edge with it, so this is one unrotated stamp per strip, as an object's is.
            if (_playerSunFresh && _playerSunRenderTarget != null)
            {
                DrawSoftGrounded(spriteBatch, Taps9, _playerSunRenderTarget, _playerSunContent, castFeet, ShadowInk, alpha, 0f,
                    _playerSunFeet - new Vector2(_playerSunContent.X, _playerSunContent.Y),
                    new Vector2(_playerSunUnbake, _playerSunUnbake), who.StandingPixel.Y, SpriteEffects.None, 0f,
                    laidDownLean: rotation);
                return;
            }
            // The baked silhouette is one cohesive image — flatten it vertically and lean it
            // about the feet as a single unit (no per-layer fragmenting), softened at the edges,
            // and sorted in strips against the floor it lies on, exactly as an NPC's is. Parity is
            // the rule here: one shadow going behind a fence while the other crossed it would be
            // the player and the villagers standing in different worlds.
            float playerWidth = LaidDownWidth(CharacterAcrossScale(rotation, stretch), SpriteEffects.None, out SpriteEffects playerFacing);
            DrawSoftGrounded(spriteBatch, Taps9, _playerRenderTarget, null, castFeet, ShadowInk, alpha, rotation,
                _playerFeetInRenderTarget, new Vector2(playerWidth, stretch),
                who.StandingPixel.Y, playerFacing, blur, shadowLengthPerHeight: stretch);
        }
    }
}