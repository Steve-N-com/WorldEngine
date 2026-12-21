using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Colossal.UI.Binding;
using UnityEngine;
using WorldEngine.Core.Panel;
using WorldEngine.Mod.UI;

namespace WorldEngine.Mod.Import
{
    /// <summary>
    /// The Advanced groups, the Developer switches, and the settings remembered between game sessions
    /// (ticket #84): Road Detail and shared Advanced options, in settings.txt in the Mod's data folder.
    /// Core decides the text (PanelSettings); this only reads and writes the file.
    /// </summary>
    public sealed partial class ImportSystem
    {
        /// <summary>The check of built roads runs at the end of an Import that built roads (ImportSystem.RoadRecheck).</summary>
        private bool _recheckBuiltRoads = PanelDefaults.RecheckBuiltRoads;

        /// <summary>The built-roads, placement-flags and road-warnings tables are written to the reports folder.</summary>
        private bool _diagnosticTables = PanelDefaults.DiagnosticTables;

        /// <summary>Every mapped surface car park is laid out and built (the trial experiments.txt "parking=all" ran alone before).</summary>
        private bool _wantParkingLots = PanelDefaults.ParkingLots;

        private readonly HashSet<string> _openGroups = new HashSet<string>(StringComparer.Ordinal);
        private string _settingsPath = string.Empty;
        private string _savedSettings = string.Empty;

        private void CreateSettingsBindings()
        {
            string group = WorldEnginePanelSystem.BindingGroup;
            // Payload: an Advanced group's id (PanelModel.AdvancedGroupIds).
            AddBinding(new TriggerBinding<string>(group, "toggleAdvancedGroup", ToggleAdvancedGroup));
            // No payload: each trigger flips the switch; ignored while an Import runs.
            AddBinding(new TriggerBinding(group, "toggleRecheckBuiltRoads", () => { if (_step == Step.Idle) _recheckBuiltRoads = !_recheckBuiltRoads; }));
            AddBinding(new TriggerBinding(group, "toggleDiagnosticTables", () => { if (_step == Step.Idle) _diagnosticTables = !_diagnosticTables; }));
            AddBinding(new TriggerBinding(group, "toggleLeftHandTraffic", () =>
            {
                if (_step == Step.Idle && _selected.Contains(WorldEngine.Core.Import.Layer.Roads) && !_panel.MapHasContent)
                    _panel.LeftHandTraffic = !_panel.LeftHandTraffic;
            }));
            AddBinding(new TriggerBinding(group, "toggleParkingLots", () => { if (_step == Step.Idle) _wantParkingLots = !_wantParkingLots; }));
            AddBinding(new TriggerBinding(group, "toggleMappedGroundPaint", () => { if (_step == Step.Idle) _panel.MappedGroundPaint = !_panel.MappedGroundPaint; }));
            AddBinding(new TriggerBinding(group, "toggleRealSeaFloor", () => { if (_step == Step.Idle) _panel.RealSeaFloor = !_panel.RealSeaFloor; }));
        }

        private void ToggleAdvancedGroup(string id)
        {
            if (!PanelModel.AdvancedGroupIds.Contains(id ?? string.Empty)) return;
            if (!_openGroups.Remove(id!)) _openGroups.Add(id!);
            _panel.OpenGroups = _openGroups.ToArray();
        }

        /// <summary>Reads the remembered settings; a missing or unreadable file leaves the defaults.</summary>
        private void LoadSettings()
        {
            _settingsPath = Path.Combine(Application.persistentDataPath, "WorldEngine", "settings.txt");
            string? text = null;
            try
            {
                if (File.Exists(_settingsPath)) text = File.ReadAllText(_settingsPath, Encoding.UTF8);
            }
            catch (Exception ex)
            {
                Mod.Log.Warn("WorldEngine could not read its settings, the defaults are used: " + ex.Message);
            }
            PanelSettings settings = PanelSettings.Parse(text);
            _detailLevel = settings.DetailLevel;
            _selected.Clear();
            _selected.UnionWith(settings.Layers);
            _treeDensity = settings.TreeDensity;
            _smoothing = settings.Smoothing;
            _roadClasses = settings.RoadClasses;
            _wantRoadBuilder = settings.WantRoadBuilder;
            _forceInvalidShape = settings.ForceInvalidShape;
            _recheckBuiltRoads = settings.RecheckBuiltRoads;
            _diagnosticTables = settings.DiagnosticTables;
            _wantParkingLots = settings.ParkingLots;
            _panel.MappedGroundPaint = settings.MappedGroundPaint;
            _panel.RealSeaFloor = settings.RealSeaFloor;
            // The file is written only once a setting changes, so untouched settings follow the defaults.
            _savedSettings = settings.ToText();
        }

        /// <summary>Writes the settings when one changed since they were read or last written; once a frame.</summary>
        private void SaveSettingsWhenChanged()
        {
            string text = new PanelSettings
            {
                DetailLevel = _detailLevel, Layers = _selected.ToArray(), TreeDensity = _treeDensity, Smoothing = _smoothing, RoadClasses = _roadClasses,
                WantRoadBuilder = _wantRoadBuilder, ForceInvalidShape = _forceInvalidShape,
                RecheckBuiltRoads = _recheckBuiltRoads, DiagnosticTables = _diagnosticTables, ParkingLots = _wantParkingLots,
                MappedGroundPaint = _panel.MappedGroundPaint, RealSeaFloor = _panel.RealSeaFloor,
            }.ToText();
            if (text == _savedSettings || _settingsPath.Length == 0) return;
            // Once per change, written or not, so a failing disk is not retried every frame.
            _savedSettings = text;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);
                File.WriteAllText(_settingsPath, text, new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                Mod.Log.Warn("WorldEngine could not save its settings: " + ex.Message);
            }
        }
    }
}
