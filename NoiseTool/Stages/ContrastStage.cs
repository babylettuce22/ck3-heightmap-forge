using NoiseTesting.Core;
using NoiseTesting.Pipeline;

namespace NoiseTesting.Stages
{
    /// <summary>
    /// Adjusts the relative heights and elevation contrast profile of the heightfield.
    ///
    /// This stage allows fine control over terrain relief, steepening or flattening hill and mountain
    /// elevations relative to lowlands or a designated pivot height (such as sea level).
    /// </summary>
    public sealed class ContrastStage : PipelineStage
    {
        public override string DisplayName => "Contrast";

        public override string Description =>
            "Adjusts relative heights and elevation contrast across land and ocean.";

        protected override IEnumerable<StageParam> DefineParams() => new StageParam[]
        {
            new EnumParam
            {
                Key = "mode", Label = "Curve Mode", Group = "Contrast",
                Options = new[] { "Linear", "S-Curve (Sigmoid)", "Gamma / Power" },
                Default = 2,
                Tooltip = "Algorithm used to adjust relative heights. Linear scales height differences proportionally; "
                        + "S-Curve steepens mid-slope transitions while preserving extremes; "
                        + "Gamma rebalances midtone elevations.",
            },
            new FloatParam
            {
                Key = "contrast", Label = "Contrast Factor", Group = "Contrast",
                Min = 0.1f, Max = 4.0f, Default = 2.10f, Decimals = 2,
                Tooltip = "Multiplies relative height differences. < 1.0 flattens terrain relief; > 1.0 steepens hills and lifts peaks.",
            },
            new FloatParam
            {
                Key = "gamma", Label = "Gamma / Power", Group = "Contrast",
                Min = 0.2f, Max = 3.5f, Default = 1.25f, Decimals = 2,
                Tooltip = "Power exponent for midtone heights. > 1.0 creates expansive low plains and sharper peaks; < 1.0 lifts terrain into high plateaus.",
            },
            new FloatParam
            {
                Key = "bias", Label = "Elevation Shift", Group = "Contrast",
                Min = -0.3f, Max = 0.3f, Default = -0.058f, Decimals = 3,
                Tooltip = "Uniform vertical offset applied to heights after contrast scaling.",
            },

            new EnumParam
            {
                Key = "pivotMode", Label = "Pivot Mode", Group = "Pivot & Scope",
                Options = new[] { "Sea Level", "Midpoint (0.5)", "Land Average", "Custom" },
                Default = 0,
                Tooltip = "Reference height that stays fixed during contrast scaling. "
                        + "'Sea Level' anchors the shoreline so sea level doesn't shift.",
            },
            new FloatParam
            {
                Key = "customPivot", Label = "Pivot Height", Group = "Pivot & Scope",
                Min = 0.0f, Max = 1.0f, Default = 0.5f, Decimals = 3,
                Tooltip = "Custom reference height used when Pivot Mode is set to 'Custom'.",
            },
            new EnumParam
            {
                Key = "targetArea", Label = "Target Area", Group = "Pivot & Scope",
                Options = new[] { "Land Only", "All Terrain", "Ocean Only" },
                Default = 0,
                Tooltip = "Selects whether contrast adjustment applies to land above sea level, ocean below sea level, or the entire heightfield.",
            },

            new FloatParam
            {
                Key = "ceiling", Label = "Height Ceiling", Group = "Limits",
                Min = 0.2f, Max = 1.0f, Default = 0.95f, Decimals = 3,
                Tooltip = "Maximum output height cap to preserve headroom for downstream passes.",
            },
            new BoolParam
            {
                Key = "keepCoastline", Label = "Protect Coastline", Group = "Limits",
                Default = true,
                Tooltip = "Prevents land cells from dropping under the waterline when contrast or bias is reduced.",
            },
        };

        public override HeightField Process(HeightField? input, StageContext ctx)
        {
            ArgumentNullException.ThrowIfNull(input);

            var p = Params;
            int w = input.Width;
            int h = input.Height;
            float sea = ctx.SeaLevel;
            float coastFloor = sea + 1f / 65535f;

            int mode = p.GetInt("mode");
            float contrast = p.GetFloat("contrast");
            float gamma = p.GetFloat("gamma");
            float bias = p.GetFloat("bias");

            int pivotMode = p.GetInt("pivotMode");
            float customPivot = p.GetFloat("customPivot");
            int targetArea = p.GetInt("targetArea");

            float ceiling = p.GetFloat("ceiling");
            bool keepCoastline = p.GetBool("keepCoastline");

            float pivot = pivotMode switch
            {
                0 => sea,
                1 => 0.5f,
                2 => ComputeLandAverage(input, sea),
                3 => customPivot,
                _ => sea
            };

            var (minVal, maxVal) = input.Range();
            float landMax = MathF.Max(maxVal, sea + 1e-4f);
            float landSpan = MathF.Max(landMax - sea, 1e-6f);
            float fullSpan = MathF.Max(maxVal - minVal, 1e-6f);

            var result = new HeightField(w, h);
            float kSigmoid = 6.0f * contrast;

            Parallel.For(0, h, new ParallelOptions { CancellationToken = ctx.Cancellation }, y =>
            {
                int row = y * w;
                for (int x = 0; x < w; x++)
                {
                    int idx = row + x;
                    float v = input.Data[idx];

                    bool isLand = v > sea;
                    if (targetArea == 0 && !isLand) // Land Only
                    {
                        result.Data[idx] = v;
                        continue;
                    }
                    if (targetArea == 2 && isLand) // Ocean Only
                    {
                        result.Data[idx] = v;
                        continue;
                    }

                    float outVal;

                    if (targetArea == 0 && pivotMode == 0) // Land Only with Sea Level Pivot
                    {
                        float normElevation = (v - sea) / landSpan;
                        normElevation = Math.Clamp(normElevation, 0f, 1f);

                        float processedNorm = mode switch
                        {
                            0 => normElevation * contrast,
                            1 => ApplySigmoid(normElevation, 0.5f, kSigmoid),
                            2 => MathF.Pow(normElevation, gamma) * contrast,
                            _ => normElevation * contrast
                        };

                        if (mode != 2 && MathF.Abs(gamma - 1.0f) > 1e-4f)
                        {
                            processedNorm = MathF.Pow(Math.Clamp(processedNorm, 0f, 1f), gamma);
                        }

                        outVal = sea + processedNorm * landSpan + bias;

                        if (keepCoastline)
                        {
                            outVal = MathF.Max(outVal, coastFloor);
                        }
                    }
                    else
                    {
                        // General terrain transformation
                        outVal = mode switch
                        {
                            0 => pivot + (v - pivot) * contrast + bias,
                            1 => ApplySigmoidGeneral(v, minVal, fullSpan, pivot, kSigmoid) + bias,
                            2 => ApplyGammaGeneral(v, minVal, fullSpan, gamma, contrast) + bias,
                            _ => pivot + (v - pivot) * contrast + bias
                        };

                        if (keepCoastline && isLand)
                        {
                            outVal = MathF.Max(outVal, coastFloor);
                        }
                    }

                    result.Data[idx] = Math.Clamp(outVal, 0f, ceiling);
                }
            });

            return result;
        }

        private static float ComputeLandAverage(HeightField field, float sea)
        {
            double sum = 0;
            long count = 0;
            var d = field.Data;
            for (int i = 0; i < d.Length; i++)
            {
                if (d[i] > sea)
                {
                    sum += d[i];
                    count++;
                }
            }
            if (count == 0) return sea;
            return (float)(sum / count);
        }

        private static float ApplySigmoid(float u, float center, float k)
        {
            float g0 = 1.0f / (1.0f + MathF.Exp(k * center));
            float g1 = 1.0f / (1.0f + MathF.Exp(-k * (1.0f - center)));
            float gVal = 1.0f / (1.0f + MathF.Exp(-k * (u - center)));
            float span = MathF.Max(g1 - g0, 1e-6f);
            return Math.Clamp((gVal - g0) / span, 0f, 1f);
        }

        private static float ApplySigmoidGeneral(float v, float minVal, float fullSpan, float pivot, float k)
        {
            float normVal = (v - minVal) / fullSpan;
            float normPivot = (pivot - minVal) / fullSpan;
            normVal = Math.Clamp(normVal, 0f, 1f);
            normPivot = Math.Clamp(normPivot, 0.01f, 0.99f);

            float normOut = ApplySigmoid(normVal, normPivot, k);
            return minVal + normOut * fullSpan;
        }

        private static float ApplyGammaGeneral(float v, float minVal, float fullSpan, float gamma, float contrast)
        {
            float normVal = Math.Clamp((v - minVal) / fullSpan, 0f, 1f);
            float normOut = MathF.Pow(normVal, gamma) * contrast;
            return minVal + normOut * fullSpan;
        }
    }
}
