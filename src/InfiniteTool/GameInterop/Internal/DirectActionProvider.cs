using InfiniteTool.Formats;
using System;
using System.Collections.Generic;
using System.IO;

namespace InfiniteTool.GameInterop.Internal
{
    public interface IDirectActionProvider
    {
        /// <summary>
        /// Returns the direct actions (action id -> writes) defined for the given game version,
        /// or an empty set if the version is unknown or the data file can't be read.
        /// </summary>
        IReadOnlyDictionary<string, DirectWrite[]> GetActions(string? version);
    }

    public class JsonDirectActionProvider : IDirectActionProvider
    {
        private static readonly IReadOnlyDictionary<string, DirectWrite[]> Empty = new Dictionary<string, DirectWrite[]>();

        // version -> (action id -> writes)
        private Dictionary<string, Dictionary<string, DirectWrite[]>>? table;

        public IReadOnlyDictionary<string, DirectWrite[]> GetActions(string? version)
        {
            if (string.IsNullOrEmpty(version)) return Empty;

            Load();

            if (table != null && table.TryGetValue(version, out var actions))
                return actions;

            return Empty;
        }

        private void Load()
        {
            if (table != null) return;

            var file = Path.Combine(Environment.CurrentDirectory, "Data", "DirectActions.json");

            try
            {
                using var json = File.OpenRead(file);
                table = Json.DeserializeDirectActions(json) ?? new();
            }
            catch (Exception)
            {
                table = new();
            }
        }
    }
}
