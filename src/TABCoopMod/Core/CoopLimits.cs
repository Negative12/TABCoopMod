using System.Drawing;

namespace TABCoopMod.Core
{
    /// <summary>
    /// Central co-op player limits and shared player color palette.
    /// Change MaxPlayers here to resize the lobby, transports and player-color table in one place.
    /// </summary>
    public static class CoopLimits
    {
        // Self-use build: Archon mode supports up to 6 players by default.
        // Lobby layout / colors are tuned for 4..6; 7+ may need additional UI layout work.
        public const int MaxPlayers = 6;

        // Multi-Faction mode: number of independent bases/factions.
        // Default is 3 (Blue/Green/Orange). Change this single constant to 4 to adapt to 4 bases.
        // Multiple players (up to MaxPlayers) may freely share the same faction.
        public const int MaxFactions = 3;

        // Back-compat alias kept for existing callers/scripts referencing MaxFactionPlayers.
        public const int MaxFactionPlayers = MaxFactions;

        public static string GetFactionDisplayName(int factionId)
        {
            switch (factionId)
            {
                case 1: return "阵营1 (蓝)";
                case 2: return "阵营2 (绿)";
                case 3: return "阵营3 (橙)";
                case 4: return "阵营4 (紫)";
                case 5: return "阵营5 (金)";
                case 6: return "阵营6 (粉)";
                default: return $"阵营{factionId}";
            }
        }

        public static string GetFactionShortLabel(int factionId)
        {
            return $"阵营{factionId}";
        }

        public static Color GetFactionColor(int factionId)
        {
            return GetPlayerColor(factionId);
        }

        // Currently only 2P / 3P balance profiles exist.
        public const int MaxBalanceEnhancementPlayers = 3;

        public static readonly Color[] PlayerColors =
        {
            Color.DodgerBlue,   // P1
            Color.SpringGreen,  // P2
            Color.Orange,       // P3
            Color.MediumPurple, // P4
            Color.Gold,         // P5
            Color.DeepPink      // P6
        };

        public static Color GetPlayerColor(int playerId)
        {
            if (playerId < 1 || PlayerColors.Length == 0) return Color.White;
            return PlayerColors[(playerId - 1) % PlayerColors.Length];
        }
    }
}
