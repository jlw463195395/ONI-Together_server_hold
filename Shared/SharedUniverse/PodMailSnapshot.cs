using System;
using System.Collections.Generic;
using System.IO;

namespace Shared.SharedUniverse
{
    /// <summary>One printing pod as the host describes it to clients.</summary>
    public sealed class PodMailPodView
    {
        public int World = -1;
        /// <summary>The host's verdict: mail on, and this pod's world is a claimed home.</summary>
        public bool Active;
        public string OwnerKey = string.Empty;
        public string OwnerName = string.Empty;
        public string WorldName = string.Empty;
        public int Destination = PodMailRules.NoDestination;
        public bool AutoSend;
        /// <summary>Outbox and transit storage contents in the storage sync format (BuildingUtils.EncodeStorageToBytes).</summary>
        public byte[] Outbox = Array.Empty<byte>();
        public byte[] Transit = Array.Empty<byte>();
    }

    public sealed class PodMailShipmentView
    {
        public int Id;
        public int From = -1;
        public int To = -1;
        public float ArriveAt;
        public float Mass;
        public int ItemCount;
        public List<MailLine> Lines = new List<MailLine>();
    }

    /// <summary>
    /// PodMailStatePacket's payload (host to clients): the switch, the transit time, every pod's settings and storage contents,
    /// and the shipments in transit. Read throws <see cref="InvalidDataException"/> on anything out of bounds.
    /// </summary>
    public sealed class PodMailSnapshot
    {
        public const byte FormatVersion = 1;
        public const int MaxPods = 64;
        public const int MaxShipments = PodMailModel.MaxShipments;
        public const int MaxLines = 16;
        public const int MaxBlob = 1 << 20;
        public const int MaxText = 128;

        public bool Enabled;
        public float TransitSeconds;
        /// <summary>The host's game time when it built this (arrival times are on the same clock).</summary>
        public float HostTime;
        public List<PodMailPodView> Pods = new List<PodMailPodView>();
        public List<PodMailShipmentView> Shipments = new List<PodMailShipmentView>();

        public PodMailPodView? FindPod(int world)
        {
            foreach (var pod in Pods)
                if (pod.World == world)
                    return pod;
            return null;
        }

        public void Write(BinaryWriter writer)
        {
            writer.Write(FormatVersion);
            writer.Write(Enabled);
            writer.Write(TransitSeconds);
            writer.Write(HostTime);
            int pods = Math.Min(Pods.Count, MaxPods);
            writer.Write(pods);
            for (int i = 0; i < pods; i++)
            {
                var p = Pods[i];
                writer.Write(p.World);
                writer.Write(p.Active);
                writer.Write(Clip(p.OwnerKey));
                writer.Write(Clip(p.OwnerName));
                writer.Write(Clip(p.WorldName));
                writer.Write(p.Destination);
                writer.Write(p.AutoSend);
                WriteBlob(writer, p.Outbox);
                WriteBlob(writer, p.Transit);
            }
            int shipments = Math.Min(Shipments.Count, MaxShipments);
            writer.Write(shipments);
            for (int i = 0; i < shipments; i++)
            {
                var s = Shipments[i];
                writer.Write(s.Id);
                writer.Write(s.From);
                writer.Write(s.To);
                writer.Write(s.ArriveAt);
                writer.Write(s.Mass);
                writer.Write(s.ItemCount);
                int lines = Math.Min(s.Lines.Count, MaxLines);
                writer.Write(lines);
                for (int j = 0; j < lines; j++)
                {
                    writer.Write(Clip(s.Lines[j].Tag));
                    writer.Write(s.Lines[j].Mass);
                    writer.Write(s.Lines[j].Units);
                }
            }
        }

        public static PodMailSnapshot Read(BinaryReader reader)
        {
            byte version = reader.ReadByte();
            if (version != FormatVersion)
                throw new InvalidDataException($"pod mail format {version}, expected {FormatVersion}");
            var snap = new PodMailSnapshot
            {
                Enabled = reader.ReadBoolean(),
                TransitSeconds = reader.ReadSingle(),
                HostTime = reader.ReadSingle(),
            };
            int pods = Count(reader.ReadInt32(), MaxPods, "pods");
            for (int i = 0; i < pods; i++)
            {
                snap.Pods.Add(new PodMailPodView
                {
                    World = reader.ReadInt32(),
                    Active = reader.ReadBoolean(),
                    OwnerKey = ReadText(reader),
                    OwnerName = ReadText(reader),
                    WorldName = ReadText(reader),
                    Destination = reader.ReadInt32(),
                    AutoSend = reader.ReadBoolean(),
                    Outbox = ReadBlob(reader),
                    Transit = ReadBlob(reader),
                });
            }
            int shipments = Count(reader.ReadInt32(), MaxShipments, "shipments");
            for (int i = 0; i < shipments; i++)
            {
                var s = new PodMailShipmentView
                {
                    Id = reader.ReadInt32(),
                    From = reader.ReadInt32(),
                    To = reader.ReadInt32(),
                    ArriveAt = reader.ReadSingle(),
                    Mass = reader.ReadSingle(),
                    ItemCount = reader.ReadInt32(),
                };
                int lines = Count(reader.ReadInt32(), MaxLines, "lines");
                for (int j = 0; j < lines; j++)
                    s.Lines.Add(new MailLine { Tag = ReadText(reader), Mass = reader.ReadSingle(), Units = reader.ReadSingle() });
                snap.Shipments.Add(s);
            }
            return snap;
        }

        private static int Count(int value, int max, string what)
        {
            if (value < 0 || value > max)
                throw new InvalidDataException($"pod mail lists {value} {what} (max {max})");
            return value;
        }

        private static string Clip(string? text)
        {
            text ??= string.Empty;
            return text.Length > MaxText ? text.Substring(0, MaxText) : text;
        }

        private static string ReadText(BinaryReader reader)
        {
            string text = reader.ReadString();
            if (text.Length > MaxText)
                throw new InvalidDataException($"pod mail text of {text.Length} characters (max {MaxText})");
            return text;
        }

        private static void WriteBlob(BinaryWriter writer, byte[]? blob)
        {
            blob ??= Array.Empty<byte>();
            if (blob.Length > MaxBlob)
                blob = Array.Empty<byte>();
            writer.Write(blob.Length);
            writer.Write(blob);
        }

        private static byte[] ReadBlob(BinaryReader reader)
        {
            int length = Count(reader.ReadInt32(), MaxBlob, "blob bytes");
            byte[] blob = reader.ReadBytes(length);
            if (blob.Length != length)
                throw new EndOfStreamException("pod mail blob cut short");
            return blob;
        }
    }
}
