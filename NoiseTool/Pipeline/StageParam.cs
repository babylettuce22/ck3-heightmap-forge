namespace NoiseTesting.Pipeline
{
    /// <summary>
    /// A declarative parameter description. Stages declare these; the UI builds itself from them.
    /// Adding a control to a page never means touching WinForms code.
    /// </summary>
    public abstract class StageParam
    {
        public required string Key { get; init; }
        public required string Label { get; init; }
        public string Group { get; init; } = "General";
        public string? Tooltip { get; init; }

        public abstract object DefaultValue { get; }
    }

    public sealed class FloatParam : StageParam
    {
        public float Min { get; init; } = 0f;
        public float Max { get; init; } = 1f;
        public float Default { get; init; } = 0.5f;
        public int Decimals { get; init; } = 2;
        public override object DefaultValue => Default;
    }

    public sealed class IntParam : StageParam
    {
        public int Min { get; init; } = 0;
        public int Max { get; init; } = 10;
        public int Default { get; init; } = 1;
        public override object DefaultValue => Default;
    }

    public sealed class BoolParam : StageParam
    {
        public bool Default { get; init; }
        public override object DefaultValue => Default;
    }

    public sealed class EnumParam : StageParam
    {
        public required string[] Options { get; init; }
        public int Default { get; init; }
        public override object DefaultValue => Default;
    }

    /// <summary>An int rendered with a "randomise" button next to it.</summary>
    public sealed class SeedParam : StageParam
    {
        public int Default { get; init; } = 1337;
        public override object DefaultValue => Default;
    }

    /// <summary>A path, rendered as a text box with a Browse button.</summary>
    public sealed class FileParam : StageParam
    {
        public string Default { get; init; } = string.Empty;

        /// <summary>Win32 dialog filter, e.g. <c>"PNG|*.png|All files|*.*"</c>.</summary>
        public string Filter { get; init; } = "All files|*.*";

        public override object DefaultValue => Default;
    }

    /// <summary>Typed storage for a stage's parameter values.</summary>
    public sealed class ParamSet
    {
        private readonly Dictionary<string, object> _values = new();
        private readonly Dictionary<string, StageParam> _defs = new();

        public IReadOnlyList<StageParam> Definitions { get; }

        public ParamSet(IEnumerable<StageParam> definitions)
        {
            Definitions = definitions.ToList();
            foreach (var d in Definitions)
            {
                _defs[d.Key] = d;
                _values[d.Key] = d.DefaultValue;
            }
        }

        public event EventHandler? Changed;

        public float GetFloat(string key) => Convert.ToSingle(_values[key]);
        public int GetInt(string key) => Convert.ToInt32(_values[key]);
        public bool GetBool(string key) => Convert.ToBoolean(_values[key]);
        public string GetString(string key) => Convert.ToString(_values[key]) ?? string.Empty;

        public void Set(string key, object value)
        {
            if (!_values.ContainsKey(key))
                throw new KeyNotFoundException($"No parameter '{key}' on this stage.");
            if (Equals(_values[key], value)) return;
            _values[key] = value;
            Changed?.Invoke(this, EventArgs.Empty);
        }

        public object Get(string key) => _values[key];

        public void ResetToDefaults()
        {
            foreach (var d in Definitions) _values[d.Key] = d.DefaultValue;
            Changed?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>Raise Changed once after a batch of Set calls made with suppression.</summary>
        public void RaiseChanged() => Changed?.Invoke(this, EventArgs.Empty);
    }
}
