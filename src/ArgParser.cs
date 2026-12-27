namespace V380Decoder.src
{
    public class ArgParser
    {
        internal const int DefaultRelayRefreshMinutes = 5;
        internal const string RelayRefreshOption = "--relay-refresh-minutes";
        internal const string RelayRefreshEnvironmentVariable = "V380_RELAY_REFRESH_MINUTES";

        internal static int GetRelayRefreshMinutes(string[] args, string environmentValue)
        {
            string option = GetArg<string>(args, RelayRefreshOption, null);
            string value = option ?? environmentValue;
            if (value == null) return DefaultRelayRefreshMinutes;
            if (int.TryParse(value, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out int minutes)) return minutes;
            string setting = option != null ? RelayRefreshOption : RelayRefreshEnvironmentVariable;
            throw new ArgumentException($"{setting} must be a non-negative whole number of minutes.");
        }

        public static T GetArg<T>(string[] args, string key, T defaultValue)
        {
            for (int i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], key, StringComparison.OrdinalIgnoreCase))
                {
                    if (typeof(T) == typeof(bool))
                        return (T)Convert.ChangeType(true, typeof(T));

                    if (i + 1 < args.Length)
                    {
                        var valueStr = args[i + 1];

                        if (typeof(T) == typeof(string))
                            return (T)(object)valueStr;

                        try
                        {
                            return (T)Convert.ChangeType(valueStr, typeof(T));
                        }
                        catch
                        {
                            throw new ArgumentException(
                                $"{key} must be of type {typeof(T).Name}");
                        }
                    }

                    throw new ArgumentException($"{key} requires a value.");
                }
            }

            return defaultValue;
        }
    }
}