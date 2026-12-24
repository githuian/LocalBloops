using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Telementor.Garage61
{
    /// <summary>
    /// Looks up the tire compound of exported laps by their Garage 61 lap IDs, since the CSV files don't have it. Only
    /// works while logged in, and only for laps the account may see through the API. Answers are remembered until
    /// Telementor closes.
    /// </summary>
    public sealed class Garage61Tires
    {
        private static readonly TimeSpan LongestLookup = TimeSpan.FromSeconds(8);
        private static readonly TimeSpan RetryFailedAfter = TimeSpan.FromMinutes(10);

        private readonly Garage61Client _client;
        private readonly Dictionary<string, (int? Compound, DateTime Until)> _known = new();

        public Garage61Tires(Garage61Client client) => _client = client;

        /// <summary>The compound of each lap; null for the ones that couldn't be looked up. Never throws.</summary>
        public Dictionary<string, int?> LookUp(IEnumerable<string> lapIds)
        {
            var ids = lapIds.Where(id => id.Length > 0).Distinct().ToList();
            List<string> ask;
            lock (_known) ask = ids.Where(id => !_known.TryGetValue(id, out var k) || k.Until < DateTime.UtcNow).ToList();

            if (ask.Count > 0 && _client.Account != null)
            {
                using var timeout = new CancellationTokenSource(LongestLookup);
                using var slots = new SemaphoreSlim(4);
                Task.WhenAll(ask.Select(id => AskAsync(id, slots, timeout.Token))).GetAwaiter().GetResult();
            }

            lock (_known) return ids.ToDictionary(id => id, id => _known.TryGetValue(id, out var k) ? k.Compound : null);
        }

        private async Task AskAsync(string id, SemaphoreSlim slots, CancellationToken cancel)
        {
            int? found = null;
            try
            {
                await slots.WaitAsync(cancel).ConfigureAwait(false);
                try { found = (await _client.GetLapAsync(id, cancel).ConfigureAwait(false)).TireCompound; }
                finally { slots.Release(); }
            }
            catch (OperationCanceledException)
            {
                return; // out of time; ask again at the next search
            }
            catch (Exception ex)
            {
                Log.Info($"Garage 61 lap {id}: tires unknown ({ex.Message})");
            }
            lock (_known) _known[id] = (found, found != null ? DateTime.MaxValue : DateTime.UtcNow + RetryFailedAfter);
        }
    }
}
