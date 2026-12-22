using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Linq;
using OPOP.Core.Models;

namespace OPOP.Core.Services
{
    public class LiveInputManager
    {
        public List<LiveInput> Inputs { get; private set; } = new();

        private readonly string filePath = "liveinputs.json";

        public LiveInputManager()
        {
            Load();
        }

        public LiveInput? Get(string? id)
        {
            if (id == null) return null;
            return Inputs.FirstOrDefault(x => x.Id == id);
        }

        public void Add(LiveInput input)
        {
            // Avoid creating a duplicate LiveInput (with a new random Id) for a source that
            // already exists. If a matching input is found (same type + source location),
            // reuse its stable Id instead of adding a second entry. Without this, re-adding
            // "the same" live source generates a new GUID, which silently orphans any
            // playlist item that still references the old LiveSourceId ("source not found").
            var existing = Inputs.FirstOrDefault(x =>
                x.SourceType == input.SourceType &&
                string.Equals(x.SourceLocation?.Trim(), input.SourceLocation?.Trim(), StringComparison.OrdinalIgnoreCase));

            if (existing != null)
            {
                existing.Name = input.Name;
                existing.SourceSlot = input.SourceSlot;
                input.Id = existing.Id;
            }
            else
            {
                Inputs.Add(input);
            }

            Save();
        }

        public void Remove(string id)
        {
            var item = Inputs.FirstOrDefault(x => x.Id == id);
            if (item != null)
            {
                Inputs.Remove(item);
                Save();
            }
        }

        public void Save()
        {
            var json = JsonSerializer.Serialize(Inputs,
                new JsonSerializerOptions { WriteIndented = true });

            File.WriteAllText(filePath, json);
        }

        public void Load()
        {
            if (!File.Exists(filePath))
            {
                Inputs = new List<LiveInput>();
                return;
            }
            try
            {
                var json = File.ReadAllText(filePath);

                // If the file is empty or contains NUL bytes it's probably corrupted; back it up and start fresh.
                if (string.IsNullOrWhiteSpace(json) || json.IndexOf('\0') >= 0)
                {
                    TryBackupCorruptFile();
                    Inputs = new List<LiveInput>();
                    Save();
                    return;
                }

                Inputs = JsonSerializer.Deserialize<List<LiveInput>>(json)
                          ?? new List<LiveInput>();
            }
            catch (JsonException)
            {
                // Corrupted JSON: move file aside and start with an empty list so app can continue.
                TryBackupCorruptFile();
                Inputs = new List<LiveInput>();
                try { Save(); } catch { }
            }
            catch
            {
                // Any other IO error: fall back to empty inputs but do not crash startup.
                Inputs = new List<LiveInput>();
            }
        }

        private void TryBackupCorruptFile()
        {
            try
            {
                var backup = filePath + ".corrupt." + System.DateTime.UtcNow.ToString("yyyyMMddHHmmss") + ".bak";
                File.Move(filePath, backup);
                try
                {
                    var logPath = Path.Combine(System.IO.Path.GetTempPath(), "opop-startup.log");
                    File.AppendAllText(logPath, $"{System.DateTime.UtcNow:O} Backed up corrupt live inputs file to: {backup}\n");
                }
                catch { }
            }
            catch { }
        }
    }
}