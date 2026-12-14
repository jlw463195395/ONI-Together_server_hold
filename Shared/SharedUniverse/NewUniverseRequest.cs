using System;
using System.Collections.Generic;
using System.Globalization;

namespace Shared.SharedUniverse
{
    /// <summary>
    /// Parsed TestHarness auto value for an unattended new universe (pure):
    /// <c>new|&lt;seed&gt;|&lt;ip&gt;|&lt;port&gt;[|&lt;colony name&gt;[|&lt;cluster id&gt;]]</c>.
    /// Empty optional fields keep the defaults (ONI's random colony name, the mod's shared-universe cluster).
    /// </summary>
    public sealed class NewUniverseRequest
    {
        public const string Mode = "new";
        public const int MaxColonyNameLength = 40;

        public int Seed;
        public string Ip = "127.0.0.1";
        public int Port = 8090;
        /// <summary>Colony (and save folder) name; null keeps the name ONI rolls.</summary>
        public string? ColonyName;
        public string ClusterId = SharedUniverseLayout.ClusterId;
        /// <summary>LAN (LiteNetLib on <see cref="Port"/>; the TestHarness path) or a Steam lobby (host dialog only).</summary>
        public HostTransport Transport = HostTransport.Lan;
        /// <summary>
        /// Host dialog: the player picks the starting crew, embarks and closes the welcome message; the TestHarness path
        /// (false) embarks with the default crew and dismisses the message itself.
        /// </summary>
        public bool Interactive;
        /// <summary>Maximum players of the lobby (host included); 0 keeps the configured size.</summary>
        public int LobbySize;
        /// <summary>Optional job identifier assigned by headless callers (e.g. DedicatedWebBridge).</summary>
        public string? JobId;
        /// <summary>Game mode preset ("Survival" or "NoSweat"); null defaults to Survival.</summary>
        public string? GameMode;
        /// <summary>Optional full ONI coordinate string parsed before applying explicit overrides.</summary>
        public string? Coordinate;
        /// <summary>Optional explicit quality setting overrides (settingId -&gt; levelId).</summary>
        public Dictionary<string, string>? QualitySettings;
        /// <summary>Optional explicit story trait overrides (storyId -&gt; "Guaranteed"|"Disabled"); overrides legacy coarse StoryTraits when provided.</summary>
        public Dictionary<string, string>? StorySettings;
        /// <summary>Optional explicit mixing setting overrides (mixingId -&gt; levelId).</summary>
        public Dictionary<string, string>? MixingSettings;
        /// <summary>Optional Shared Universe mod setting overrides applied prior to worldgen.</summary>
        public SharedUniverseSettingsOverrides? SharedUniverseOverrides;

        public static bool TryParse(string? auto, out NewUniverseRequest request, out string error)
        {
            request = new NewUniverseRequest();
            error = string.Empty;
            if (string.IsNullOrWhiteSpace(auto))
            {
                error = "empty";
                return false;
            }

            string[] parts = auto!.Split('|');
            if (!string.Equals(parts[0].Trim(), Mode, StringComparison.OrdinalIgnoreCase))
            {
                error = $"not a '{Mode}' request";
                return false;
            }
            if (parts.Length < 2 || parts.Length > 6)
            {
                error = "expected new|<seed>|<ip>|<port>[|<colony name>[|<cluster id>]]";
                return false;
            }

            if (!int.TryParse(parts[1].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out request.Seed))
            {
                error = $"seed '{parts[1]}' is not a non-negative integer";
                return false;
            }
            if (parts.Length >= 3 && parts[2].Trim().Length > 0)
                request.Ip = parts[2].Trim();
            if (parts.Length >= 4 && parts[3].Trim().Length > 0)
            {
                if (!int.TryParse(parts[3].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out request.Port) || request.Port < 1 || request.Port > 65535)
                {
                    error = $"port '{parts[3]}' is not in 1-65535";
                    return false;
                }
            }
            if (parts.Length >= 5 && parts[4].Trim().Length > 0)
            {
                string name = parts[4].Trim();
                if (!IsValidColonyName(name))
                {
                    error = $"colony name '{name}' must be 1-{MaxColonyNameLength} letters, digits, spaces, '-' or '_'";
                    return false;
                }
                request.ColonyName = name;
            }
            if (parts.Length >= 6 && parts[5].Trim().Length > 0)
            {
                string cluster = parts[5].Trim();
                if (cluster.IndexOf(' ') >= 0)
                {
                    error = $"cluster id '{cluster}' contains a space";
                    return false;
                }
                request.ClusterId = cluster;
            }
            return true;
        }

        /// <summary>The seed tried after <paramref name="seed"/> failed worldgen; seeds are non-negative, so the last one wraps to 0.</summary>
        public static int NextSeed(int seed) => seed < 0 || seed == int.MaxValue ? 0 : seed + 1;

        /// <summary>The colony name becomes a save folder, so only a conservative character set is accepted.</summary>
        public static bool IsValidColonyName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name) || name!.Length > MaxColonyNameLength || name.Trim() != name)
                return false;
            foreach (char c in name)
                if (!(char.IsLetterOrDigit(c) || c == ' ' || c == '-' || c == '_'))
                    return false;
            return true;
        }

        public override string ToString()
        {
            string where = Transport == HostTransport.Steam ? "steam" : $"{Ip}:{Port}";
            string extra = (Interactive ? " interactive" : string.Empty) + (LobbySize > 0 ? $" lobby={LobbySize}" : string.Empty);
            return $"seed={Seed} cluster={ClusterId} listen={where} colony={ColonyName ?? "(random)"}{extra}";
        }
    }

    /// <summary>How a new universe is hosted.</summary>
    public enum HostTransport : byte
    {
        Lan = 0,
        Steam = 1,
    }

    /// <summary>Optional Shared Universe mod setting overrides applied during headless world creation.</summary>
    public sealed class SharedUniverseSettingsOverrides
    {
        public bool? PerWorldImmigration;
        public bool? PerPlayerResearch;
        public bool? PerPlayerSchedules;
        public bool? PerWorldPause;
        public bool? PodMail;
        public float? PodMailTransitCycles;

        public bool HasAny =>
            PerWorldImmigration.HasValue
            || PerPlayerResearch.HasValue
            || PerPlayerSchedules.HasValue
            || PerWorldPause.HasValue
            || PodMail.HasValue
            || PodMailTransitCycles.HasValue;
    }

    /// <summary>Thread-safe progress snapshot for <c>NewUniverseFlow</c> polled by the Dedicated Web Bridge.</summary>
    public sealed class NewUniverseStatusSnapshot
    {
        public string JobId = string.Empty;
        public bool Running;
        public string Step = "idle";
        public double Percent;
        public int Seed;
        public int Attempt;
        public int MaxAttempts;
        public double ElapsedSec;
        public string Coordinate = string.Empty;
        public string SavePath = string.Empty;
        public string LastReport = string.Empty;
        public string? Error;
        public bool Completed;

        public NewUniverseStatusSnapshot Clone() => (NewUniverseStatusSnapshot)MemberwiseClone();
    }
}
