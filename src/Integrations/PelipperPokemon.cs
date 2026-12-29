using System;
using System.Collections.Generic;
using System.Reflection;
using Microsoft.Xna.Framework;
using StardewValley;

namespace SDVRadiance
{
    /// <summary>Where Pelipper Town draws a Pokemon, read from the Pokemon itself.</summary>
    /// <remarks>
    /// Pelipper Town's Pokemon are NPCs with their own draw: each species has its own scale
    /// (anything from 0.5 to 8 instead of the game's 4), and its feet are a point of its own inside
    /// the frame rather than the frame's bottom edge. A shadow worked out the way the game places a
    /// villager stood at the wrong size and off the Pokemon's feet (reported by Koda425). This reads
    /// the same fields Pelipper's draw reads, so the shadow follows whatever it draws.
    /// </remarks>
    internal static class PelipperPokemon
    {
        /// <summary>A Pokemon as Pelipper draws it this frame.</summary>
        /// <param name="FeetWorld">The point its feet are pinned to, in world pixels, without the jump.</param>
        /// <param name="PixelScale">Screen pixels per texture pixel (the game's villagers are 4).</param>
        /// <param name="FootAnchor">Where the feet sit inside the frame, in texture pixels.</param>
        /// <param name="PoolHalfWidth">Half the width of the round shadow Pelipper gives it, in world pixels.</param>
        internal readonly record struct Pose(Vector2 FeetWorld, float PixelScale, Vector2 FootAnchor, float PoolHalfWidth);

        /// <summary>Half the width of the game's round shadow picture, which Pelipper scales per species.</summary>
        private const float RoundShadowHalfTexels = 6f;

        private sealed class Readers
        {
            internal FieldInfo DrawScale = null!;
            internal FieldInfo ShadowScale = null!;
            internal FieldInfo FootAnchor = null!;
            internal FieldInfo AnimationFrameOffset = null!;
            internal PropertyInfo VisualScaleMultiplier = null!;
            internal MethodInfo PresentationBoundingBox = null!;
        }

        private static readonly Dictionary<Type, Readers?> ReadersByType = [];
        private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        /// <summary>The pose of a Pelipper Town Pokemon, or false for every other NPC.</summary>
        internal static bool TryRead(NPC npc, out Pose pose)
        {
            pose = default;
            Readers? readers = ReadersFor(npc.GetType());
            if (readers == null)
                return false;
            try
            {
                float drawScale = (float)readers.DrawScale.GetValue(npc)!;
                float visualScale = (float)readers.VisualScaleMultiplier.GetValue(npc)!;
                var footAnchor = (Vector2)readers.FootAnchor.GetValue(npc)!;
                var frameOffset = (Vector2)readers.AnimationFrameOffset.GetValue(npc)!;
                var box = (Rectangle)readers.PresentationBoundingBox.Invoke(npc, null)!;
                float pixelScale = drawScale * visualScale;
                float poolHalfWidth = (float)readers.ShadowScale.GetValue(npc)! * visualScale * RoundShadowHalfTexels;
                if (!(pixelScale > 0f))
                    return false;
                pose = new Pose(new Vector2(box.Center.X, box.Bottom) + frameOffset * pixelScale, pixelScale, footAnchor, poolHalfWidth);
                return true;
            }
            catch (Exception)
            {
                // A Pelipper update that renames one of these leaves the Pokemon on the ordinary path.
                ReadersByType[npc.GetType()] = null;
                return false;
            }
        }

        private static Readers? ReadersFor(Type type)
        {
            if (ReadersByType.TryGetValue(type, out Readers? known))
                return known;
            Readers? found = null;
            if (type.Name == "PokemonNpc" && type.Namespace != null && type.Namespace.StartsWith("PelipperTown", StringComparison.Ordinal))
            {
                var readers = new Readers
                {
                    DrawScale = type.GetField("_drawScale", Instance)!,
                    ShadowScale = type.GetField("_shadowScale", Instance)!,
                    FootAnchor = type.GetField("_footAnchor", Instance)!,
                    AnimationFrameOffset = type.GetField("_animationFrameOffset", Instance)!,
                    VisualScaleMultiplier = type.GetProperty("VisualScaleMultiplier", Instance)!,
                    PresentationBoundingBox = type.GetMethod("GetLocalPresentationBoundingBox", Instance, null, Type.EmptyTypes, null)!,
                };
                bool complete = readers.DrawScale?.FieldType == typeof(float)
                    && readers.ShadowScale?.FieldType == typeof(float)
                    && readers.FootAnchor?.FieldType == typeof(Vector2)
                    && readers.AnimationFrameOffset?.FieldType == typeof(Vector2)
                    && readers.VisualScaleMultiplier?.PropertyType == typeof(float)
                    && readers.PresentationBoundingBox?.ReturnType == typeof(Rectangle);
                found = complete ? readers : null;
            }
            ReadersByType[type] = found;
            return found;
        }
    }
}
