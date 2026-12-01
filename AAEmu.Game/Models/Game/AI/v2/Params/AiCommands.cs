using System.Globalization;

using AAEmu.Game.Models.Game.AI.Enums;

namespace AAEmu.Game.Models.Game.AI.v2.Params;

public class AiCommands
{
    internal const double TimeoutMillisecondsThreshold = 100.0;

    public uint Id { get; set; }
    public uint CmdSetId { get; set; } // cmd_set_id
    public AiCommandCategory CmdId { get; set; } // cmd_id
    public uint Param1 { get; set; } // param1
    public double Param1Exact { get; set; } // fractional/text-parsed param1 for Timeout
    public string Param2 { get; set; } // param2

    /// <summary>
    /// Converts a Timeout param1 value into a pause duration.
    /// Values below 100 are seconds (preserving fractional pauses like 12.5);
    /// values from 100 upward are milliseconds (e.g. row 2361's 1500 -> 1.5 s).
    /// </summary>
    internal TimeSpan GetTimeoutDuration() => ResolveTimeoutDuration(Param1Exact > 0 ? Param1Exact : Param1);

    internal static TimeSpan ResolveTimeoutDuration(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value) || value <= 0)
            return TimeSpan.Zero;

        var milliseconds = value >= TimeoutMillisecondsThreshold ? value : value * 1000.0;
        return TimeSpan.FromMilliseconds(Math.Round(milliseconds));
    }

    internal static double ParseTimeoutValue(object rawValue)
    {
        if (rawValue is null or DBNull)
            return 0;

        switch (rawValue)
        {
            case double d:
                return d;
            case float f:
                return f;
            case long l:
                return l;
            case int i:
                return i;
            case decimal m:
                return (double)m;
            default:
                var text = Convert.ToString(rawValue, CultureInfo.InvariantCulture)?.Trim();
                if (string.IsNullOrEmpty(text))
                    return 0;

                var end = 0;
                var hasDot = false;
                if (end < text.Length && (text[end] == '+' || text[end] == '-'))
                    end++;
                while (end < text.Length)
                {
                    var c = text[end];
                    if (char.IsDigit(c))
                        end++;
                    else if (c == '.' && !hasDot)
                    {
                        hasDot = true;
                        end++;
                    }
                    else
                        break;
                }

                return end > 0 && double.TryParse(text[..end], NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                    ? parsed
                    : 0;
        }
    }
}
