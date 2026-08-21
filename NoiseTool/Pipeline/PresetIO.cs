using System.Text.Json;
using System.Text.Json.Serialization;

namespace NoiseTesting.Pipeline
{
    /// <summary>Outcome of a load, including anything that had to be skipped or corrected.</summary>
    public sealed record PresetLoadResult(
        int StagesLoaded,
        int StagesSkipped,
        IReadOnlyList<string> Warnings);

    /// <summary>
    /// Reads and writes the pipeline as JSON.
    ///
    /// Presets are deliberately tolerant. A stage type that no longer exists, a parameter that
    /// was renamed, a value that has since been given a narrower range — none of these are
    /// treated as fatal, because the alternative is that every change to a stage silently
    /// invalidates every preset saved before it. Anything that cannot be honoured is reported
    /// as a warning and the rest still loads.
    ///
    /// Values are written by their parameter's own type rather than by whatever JSON happens to
    /// hold, and are range-clamped on the way in. Without that a hand-edited or out-of-date file
    /// could put a value outside a control's bounds, which the WinForms spinners throw on.
    /// </summary>
    public static class PresetIO
    {
        public const string FormatId = "ck3-heightmap-forge-preset";
        public const int CurrentVersion = 1;
        public const string FileFilter = "Heightmap preset (*.json)|*.json|All files|*.*";

        private static readonly JsonSerializerOptions Options = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        };

        public static void Save(HeightPipeline pipeline, string path)
        {
            var dto = new PresetDto
            {
                Format = FormatId,
                Version = CurrentVersion,
                Saved = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                Project = new ProjectDto
                {
                    BaseWidth = pipeline.BaseWidth,
                    BaseHeight = pipeline.BaseHeight,
                    MasterSeed = pipeline.MasterSeed,
                    SeaLevel = pipeline.SeaLevel,
                    PreviewLongEdge = pipeline.PreviewLongEdge,
                },
                Stages = pipeline.Stages.Select(s => new StageDto
                {
                    Type = s.GetType().Name,
                    Name = s.DisplayName,
                    Enabled = s.Enabled,
                    Params = s.Params.Definitions.ToDictionary(d => d.Key, d => (object?)s.Params.Get(d.Key)),
                }).ToList(),
            };

            // Write to a temporary file first: a crash midway through must not leave the user
            // with a truncated preset where a working one used to be.
            string temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(dto, Options));
            File.Move(temp, path, overwrite: true);
        }

        public static PresetLoadResult Load(HeightPipeline pipeline, string path)
        {
            PresetDto? dto;
            try
            {
                dto = JsonSerializer.Deserialize<PresetDto>(File.ReadAllText(path), Options);
            }
            catch (JsonException e)
            {
                throw new InvalidDataException(
                    $"{Path.GetFileName(path)} is not valid JSON: {e.Message}", e);
            }

            if (dto is null)
                throw new InvalidDataException($"{Path.GetFileName(path)} is empty.");

            var warnings = new List<string>();

            if (!string.IsNullOrEmpty(dto.Format) && dto.Format != FormatId)
                warnings.Add($"File claims format '{dto.Format}', expected '{FormatId}'. Loading anyway.");

            if (dto.Version > CurrentVersion)
                warnings.Add($"Preset is version {dto.Version}, this build understands {CurrentVersion}. "
                           + "Anything newer has been ignored.");

            if (dto.Stages is null || dto.Stages.Count == 0)
                throw new InvalidDataException($"{Path.GetFileName(path)} contains no stages.");

            var stages = new List<PipelineStage>();
            int skipped = 0;

            foreach (var sd in dto.Stages)
            {
                if (string.IsNullOrWhiteSpace(sd.Type))
                {
                    warnings.Add("A stage entry has no type and was skipped.");
                    skipped++;
                    continue;
                }

                var stage = StageRegistry.CreateByTypeName(sd.Type);
                if (stage is null)
                {
                    warnings.Add($"Unknown stage type '{sd.Type}' was skipped.");
                    skipped++;
                    continue;
                }

                stage.Enabled = sd.Enabled;
                ApplyParams(stage, sd, warnings);
                stages.Add(stage);
            }

            if (stages.Count == 0)
                throw new InvalidDataException(
                    $"None of the {dto.Stages.Count} stage(s) in {Path.GetFileName(path)} could be loaded.");

            // Project settings are applied only once the stages are known to be usable, so a
            // failed load leaves the existing pipeline entirely untouched.
            if (dto.Project is { } proj)
            {
                pipeline.BaseWidth = Math.Clamp(proj.BaseWidth, 256, 32768);
                pipeline.BaseHeight = Math.Clamp(proj.BaseHeight, 256, 32768);
                pipeline.MasterSeed = proj.MasterSeed;
                pipeline.SeaLevel = Math.Clamp(proj.SeaLevel, 0.005f, 0.95f);
                if (proj.PreviewLongEdge >= 0) pipeline.PreviewLongEdge = proj.PreviewLongEdge;

                if (proj.BaseWidth != pipeline.BaseWidth || proj.BaseHeight != pipeline.BaseHeight)
                    warnings.Add($"Base resolution {proj.BaseWidth}x{proj.BaseHeight} was clamped "
                               + $"to {pipeline.BaseWidth}x{pipeline.BaseHeight}.");
            }

            pipeline.ReplaceAll(stages);
            return new PresetLoadResult(stages.Count, skipped, warnings);
        }

        private static void ApplyParams(PipelineStage stage, StageDto sd, List<string> warnings)
        {
            if (sd.Params is null) return;

            var known = stage.Params.Definitions.ToDictionary(d => d.Key);

            foreach (var (key, raw) in sd.Params)
            {
                if (!known.TryGetValue(key, out var def))
                {
                    warnings.Add($"{stage.DisplayName}: unknown setting '{key}' ignored.");
                    continue;
                }

                if (raw is not JsonElement el) continue;

                try
                {
                    var (value, clamped) = Coerce(def, el);
                    if (value is null)
                    {
                        warnings.Add($"{stage.DisplayName}: '{key}' has an unusable value, left at default.");
                        continue;
                    }
                    if (clamped)
                        warnings.Add($"{stage.DisplayName}: '{def.Label}' was out of range and has been clamped.");

                    stage.Params.Set(key, value);
                }
                catch (Exception e) when (e is InvalidOperationException or FormatException)
                {
                    warnings.Add($"{stage.DisplayName}: '{key}' has the wrong type, left at default.");
                }
            }
        }

        /// <summary>
        /// Converts a JSON value to the CLR type the parameter actually stores, clamped to its
        /// declared range. Returns null when the JSON cannot represent the parameter at all.
        /// </summary>
        private static (object? Value, bool Clamped) Coerce(StageParam def, JsonElement el)
        {
            switch (def)
            {
                case FloatParam f:
                {
                    if (!TryGetSingle(el, out float v)) return (null, false);
                    float c = Math.Clamp(v, f.Min, f.Max);
                    return (c, c != v);
                }
                case IntParam i:
                {
                    if (!TryGetInt(el, out int v)) return (null, false);
                    int c = Math.Clamp(v, i.Min, i.Max);
                    return (c, c != v);
                }
                case SeedParam:
                {
                    if (!TryGetInt(el, out int v)) return (null, false);
                    return (v, false);
                }
                case BoolParam:
                    return el.ValueKind switch
                    {
                        JsonValueKind.True => ((object?)true, false),
                        JsonValueKind.False => ((object?)false, false),
                        _ => (null, false),
                    };
                case EnumParam en:
                {
                    // Accept the option's name as well as its index, since a name survives
                    // options being reordered and is far easier to hand-edit.
                    if (el.ValueKind == JsonValueKind.String)
                    {
                        string s = el.GetString() ?? "";
                        int idx = Array.FindIndex(en.Options,
                            o => string.Equals(o, s, StringComparison.OrdinalIgnoreCase));
                        return idx >= 0 ? (idx, false) : (null, false);
                    }
                    if (!TryGetInt(el, out int v)) return (null, false);
                    int c = Math.Clamp(v, 0, Math.Max(en.Options.Length - 1, 0));
                    return (c, c != v);
                }
                case FileParam:
                    return el.ValueKind == JsonValueKind.String
                        ? (el.GetString() ?? string.Empty, false)
                        : (null, false);
                default:
                    return (null, false);
            }
        }

        private static bool TryGetSingle(JsonElement el, out float value)
        {
            value = 0f;
            if (el.ValueKind != JsonValueKind.Number) return false;
            if (!el.TryGetDouble(out double d) || double.IsNaN(d) || double.IsInfinity(d)) return false;
            value = (float)d;
            return true;
        }

        private static bool TryGetInt(JsonElement el, out int value)
        {
            value = 0;
            if (el.ValueKind != JsonValueKind.Number) return false;
            if (el.TryGetInt32(out value)) return true;

            // Tolerate 6.0 where 6 was meant — hand-edited files and other writers do this.
            if (el.TryGetDouble(out double d) && d >= int.MinValue && d <= int.MaxValue)
            {
                value = (int)Math.Round(d);
                return true;
            }
            return false;
        }

        private sealed class PresetDto
        {
            public string? Format { get; set; }
            public int Version { get; set; }
            public string? Saved { get; set; }
            public ProjectDto? Project { get; set; }
            public List<StageDto>? Stages { get; set; }
        }

        private sealed class ProjectDto
        {
            public int BaseWidth { get; set; } = 2048;
            public int BaseHeight { get; set; } = 1024;
            public int MasterSeed { get; set; }
            public float SeaLevel { get; set; } = Core.Ck3.SeaLevelNormalised;
            public int PreviewLongEdge { get; set; } = 1024;
        }

        private sealed class StageDto
        {
            public string? Type { get; set; }
            public string? Name { get; set; }
            public bool Enabled { get; set; } = true;
            public Dictionary<string, object?>? Params { get; set; }
        }
    }
}
