using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using Newtonsoft.Json;

namespace TCAMultiplayer.Compatibility
{
    internal static class ModActivationJournal
    {
        internal static ModActivation Consume(string root, string token, string game, DateTime now, Func<int, long, bool> alive = null)
        {
            alive = alive ?? IsAlive;
            string path = ModStoragePaths.Within(root, "activation.json");
            using (var guard = new FileStream(ModStoragePaths.Within(root, "activation.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                var ticket = JsonConvert.DeserializeObject<ModActivation>(Encoding.UTF8.GetString(ModContentStore.ReadLimited(path, 16384)));
                if (!Guid.TryParseExact(token, "N", out _) || ticket == null || ticket.Token != token || ticket.Consumed
                    || ticket.Game != game || !ModProfileManifest.IsHash(ticket.Profile) || ticket.CreatedUtc > now.AddMinutes(5)
                    || now - ticket.CreatedUtc > TimeSpan.FromDays(1) || alive(ticket.ParentPid, ticket.ParentStarted))
                    throw new InvalidDataException("Expired or changed lobby activation. Your normal mods will load.");
                ticket.Consumed = true;
                ModStoragePaths.WriteAtomic(path, Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(ticket)));
                return ticket;
            }
        }
        internal static string Lease(string root, string profile)
        {
            var process = Process.GetCurrentProcess();
            var ticket = new ModActivation { Profile = profile, ParentPid = process.Id, ParentStarted = process.StartTime.ToUniversalTime().Ticks };
            string path = ModStoragePaths.Within(root, "leases/" + ticket.ParentPid + "-" + ticket.ParentStarted + "-" + Guid.NewGuid().ToString("N") + ".json");
            ModStoragePaths.WriteAtomic(path, Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(ticket))); return path;
        }
        internal static HashSet<string> Protected(string root, Func<int, long, bool> alive = null)
        {
            alive = alive ?? IsAlive; var result = new HashSet<string>();
            string directory = ModStoragePaths.Within(root, "leases");
            if (Directory.Exists(directory)) foreach (string path in ModStoragePaths.EnumerateFiles(directory))
            {
                var ticket = JsonConvert.DeserializeObject<ModActivation>(Encoding.UTF8.GetString(ModContentStore.ReadLimited(path, 16384)));
                if (ticket == null || !ModProfileManifest.IsHash(ticket.Profile)) throw new InvalidDataException("Invalid cache lease; cleanup stopped.");
                if (alive(ticket.ParentPid, ticket.ParentStarted)) result.Add(ticket.Profile); else File.Delete(path);
            }
            string activation = ModStoragePaths.Within(root, "activation.json");
            if (File.Exists(activation))
            {
                var ticket = JsonConvert.DeserializeObject<ModActivation>(Encoding.UTF8.GetString(ModContentStore.ReadLimited(activation, 16384)));
                if (ticket != null && !ticket.Consumed && ModProfileManifest.IsHash(ticket.Profile) && DateTime.UtcNow - ticket.CreatedUtc < TimeSpan.FromDays(1)) result.Add(ticket.Profile);
            }
            return result;
        }
        internal static bool IsAlive(int pid, long started)
        {
            try { using (var process = Process.GetProcessById(pid)) return !process.HasExited && process.StartTime.ToUniversalTime().Ticks == started; }
            catch (ArgumentException) { return false; }
        }
    }
}
