using System.IO;

namespace Shared.Rockets
{
    /// <summary>
    /// A rocket interior world as the host created it: world id, grid offset, size and interior template. Clients create
    /// exactly this world (the host's id and offset) when the host announces it, never one of their own: the game picks the
    /// lowest unused world id and the first free grid area, and both depend on what each machine created or freed so far.
    /// </summary>
    public struct InteriorWorldSpec
    {
        public const int MaxTemplateLength = 128;
        public const int MaxSide = 1024;

        /// <summary>The game's free-space search treats every placed world as this many cells wider and taller.</summary>
        public const int PlacementMargin = 2;

        public int WorldId;
        public int OffsetX;
        public int OffsetY;
        public int Width;
        public int Height;
        public string Template;

        public bool IsValid =>
            WorldId >= 0 && WorldId < 255 && OffsetX >= 0 && OffsetY >= 0
            && Width > 0 && Height > 0 && Width <= MaxSide && Height <= MaxSide
            && (Template == null || Template.Length <= MaxTemplateLength);

        public bool FitsGrid(int gridWidth, int gridHeight) =>
            OffsetX + Width <= gridWidth && OffsetY + Height <= gridHeight;

        public bool SameArea(int worldId, int offsetX, int offsetY, int width, int height) =>
            WorldId == worldId && OffsetX == offsetX && OffsetY == offsetY && Width == width && Height == height;

        /// <summary>True when the rectangles share at least one cell.</summary>
        public static bool Overlaps(int ax, int ay, int aw, int ah, int bx, int by, int bw, int bh) =>
            ax < bx + bw && ax + aw > bx && ay < by + bh && ay + ah > by;

        /// <summary>True when the game's free-space search would not place A next to B (B plus the margin).</summary>
        public static bool Crowds(int ax, int ay, int aw, int ah, int bx, int by, int bw, int bh) =>
            ax < bx + bw + PlacementMargin && ax + aw + PlacementMargin > bx
            && ay < by + bh + PlacementMargin && ay + ah + PlacementMargin > by;

        public void Write(BinaryWriter writer)
        {
            writer.Write(WorldId);
            writer.Write(OffsetX);
            writer.Write(OffsetY);
            writer.Write(Width);
            writer.Write(Height);
            writer.Write(Template ?? string.Empty);
        }

        /// <summary>Reads what <see cref="Write"/> wrote; throws <see cref="InvalidDataException"/> on an impossible spec.</summary>
        public static InteriorWorldSpec Read(BinaryReader reader)
        {
            var spec = new InteriorWorldSpec
            {
                WorldId = reader.ReadInt32(),
                OffsetX = reader.ReadInt32(),
                OffsetY = reader.ReadInt32(),
                Width = reader.ReadInt32(),
                Height = reader.ReadInt32(),
                Template = reader.ReadString(),
            };
            if (!spec.IsValid)
                throw new InvalidDataException($"impossible interior world {spec}");
            return spec;
        }

        public override string ToString() => $"w{WorldId}@{OffsetX},{OffsetY} {Width}x{Height} {Template}";
    }

    /// <summary>What a client does with the host's announcement of a new interior world (<see cref="InteriorPlanner.Decide"/>).</summary>
    public enum InteriorAction : byte
    {
        /// <summary>Create the world now, with the host's id and offset.</summary>
        Create = 0,
        /// <summary>The habitat's door already points at a world with the host's id and area (saved, or a repeated announcement).</summary>
        AlreadyPresent,
        /// <summary>The habitat module (its exterior door with a craft) is not on this client yet.</summary>
        WaitForDoor,
        /// <summary>The area is still held by an interior this client destroyed this frame (freed on the next one).</summary>
        WaitForSpace,
        /// <summary>The id or the area belongs to another live world here: the client diverged and must not create it.</summary>
        Conflict,
        /// <summary>The spec cannot be placed in this grid at all.</summary>
        Reject,
    }

    /// <summary>What the client found when it looked at an announcement (filled by the game side).</summary>
    public struct InteriorFacts
    {
        public bool SpecValid;
        public bool FitsGrid;
        public bool DoorFound;
        /// <summary>The door already has a target world (its saved targetWorldId or one created before).</summary>
        public bool DoorHasWorld;
        /// <summary>That world has the host's id, offset and size.</summary>
        public bool DoorWorldMatches;
        /// <summary>A live world other than the door's already uses the host's id.</summary>
        public bool IdTakenByOther;
        public bool OverlapsLiveWorld;
        public bool OverlapsPendingRemoval;
    }

    public static class InteriorPlanner
    {
        /// <summary>Seconds between retries of a waiting announcement.</summary>
        public const float RetrySeconds = 0.25f;

        /// <summary>A habitat a few seconds late (its build packet queued behind other traffic) still gets its world.</summary>
        public const int MaxDoorWaits = 120;

        /// <summary>Freed areas come back on the next frame; a few retries are plenty.</summary>
        public const int MaxSpaceWaits = 20;

        public static InteriorAction Decide(InteriorFacts facts)
        {
            if (!facts.SpecValid || !facts.FitsGrid)
                return InteriorAction.Reject;
            if (!facts.DoorFound)
                return InteriorAction.WaitForDoor;
            if (facts.DoorHasWorld)
                return facts.DoorWorldMatches ? InteriorAction.AlreadyPresent : InteriorAction.Conflict;
            if (facts.IdTakenByOther || facts.OverlapsLiveWorld)
                return InteriorAction.Conflict;
            if (facts.OverlapsPendingRemoval)
                return InteriorAction.WaitForSpace;
            return InteriorAction.Create;
        }

        public static bool ShouldRetry(InteriorAction action, int attempts)
        {
            switch (action)
            {
                case InteriorAction.WaitForDoor: return attempts < MaxDoorWaits;
                case InteriorAction.WaitForSpace: return attempts < MaxSpaceWaits;
                default: return false;
            }
        }

        /// <summary>
        /// A client never creates an interior on its own (the game would pick its own id and offset); it only creates the
        /// worlds the host announces. Offline games and the host keep the game's own behaviour.
        /// </summary>
        public static bool MayCreateLocally(bool isClient, bool hostDirected) => !isClient || hostDirected;
    }
}
