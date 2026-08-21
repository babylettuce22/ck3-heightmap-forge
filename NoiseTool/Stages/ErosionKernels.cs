using ComputeSharp;

namespace NoiseTesting.Stages
{
    // GPU kernels for the hydraulic + thermal erosion stage.
    //
    // Virtual-pipe hydraulic model (Mei, Decaudin & Hu, 2007): each cell exchanges water with
    // its four neighbours through pipes whose flow is driven by the difference in water
    // surface height. Sediment is picked up where fast water runs over steep ground and
    // dropped where it slows, then carried downstream by advection.
    //
    // Three conventions hold throughout:
    //   * Flux components are (left, right, up, down) — .X .Y .Z .W — where "up" is y-1.
    //   * All heights are in *relief units*, not the pipeline's 0..1 range. The stage scales
    //     on upload and back down on readback, so slopes here are real gradients rather than
    //     the vanishingly small ones a CK3 height budget would otherwise produce. One cell is
    //     one relief unit horizontally, which makes a bare difference between neighbours a
    //     true dimensionless slope and keeps it that way at any resolution.
    //   * Flux is a volume rate, not a velocity. Dividing by the water column converts one to
    //     the other; the two are not interchangeable and conflating them silently disables
    //     sediment transport.
    //
    // Every kernel writes only its own cell. Where a pass needs to read neighbours of a
    // buffer it also modifies, terrain is double-buffered rather than updated in place.

    /// <summary>Uniform rainfall.</summary>
    [ThreadGroupSize(DefaultThreadGroupSizes.XY)]
    [GeneratedComputeShaderDescriptor]
    internal readonly partial struct AddRainKernel(
        ReadWriteBuffer<float> water,
        ReadWriteBuffer<float> terrain,
        int width, int height, float amount, float seaLevel) : IComputeShader
    {
        public void Execute()
        {
            int x = ThreadIds.X, y = ThreadIds.Y;
            if (x >= width || y >= height) return;
            int i = y * width + x;

            // Rain on the sea would just drive flow that erodes the coastline from outside.
            if (terrain[i] <= seaLevel) { water[i] = 0f; return; }
            water[i] += amount;
        }
    }

    /// <summary>Outflow flux per pipe, scaled so a cell can never drain more water than it holds.</summary>
    [ThreadGroupSize(DefaultThreadGroupSizes.XY)]
    [GeneratedComputeShaderDescriptor]
    internal readonly partial struct FluxKernel(
        ReadWriteBuffer<float> terrain,
        ReadWriteBuffer<float> water,
        ReadWriteBuffer<Float4> flux,
        int width, int height, float dt, float gravity, float damping) : IComputeShader
    {
        public void Execute()
        {
            int x = ThreadIds.X, y = ThreadIds.Y;
            if (x >= width || y >= height) return;
            int i = y * width + x;

            float d = water[i];
            float h = terrain[i] + d;
            Float4 f = flux[i] * damping;

            float fl = 0f, fr = 0f, fu = 0f, fd = 0f;

            if (x > 0)
            {
                int n = i - 1;
                fl = Hlsl.Max(0f, f.X + dt * gravity * (h - (terrain[n] + water[n])));
            }
            if (x < width - 1)
            {
                int n = i + 1;
                fr = Hlsl.Max(0f, f.Y + dt * gravity * (h - (terrain[n] + water[n])));
            }
            if (y > 0)
            {
                int n = i - width;
                fu = Hlsl.Max(0f, f.Z + dt * gravity * (h - (terrain[n] + water[n])));
            }
            if (y < height - 1)
            {
                int n = i + width;
                fd = Hlsl.Max(0f, f.W + dt * gravity * (h - (terrain[n] + water[n])));
            }

            float sum = fl + fr + fu + fd;
            if (sum > 0f)
            {
                // Cell area is 1, so the available volume is simply the water depth.
                float k = Hlsl.Min(1f, d / (sum * dt));
                fl *= k; fr *= k; fu *= k; fd *= k;
            }

            flux[i] = new Float4(fl, fr, fu, fd);
        }
    }

    /// <summary>Water depth update from the divergence of the flux field.</summary>
    [ThreadGroupSize(DefaultThreadGroupSizes.XY)]
    [GeneratedComputeShaderDescriptor]
    internal readonly partial struct ApplyFluxKernel(
        ReadWriteBuffer<float> water,
        ReadWriteBuffer<Float4> flux,
        int width, int height, float dt) : IComputeShader
    {
        public void Execute()
        {
            int x = ThreadIds.X, y = ThreadIds.Y;
            if (x >= width || y >= height) return;
            int i = y * width + x;

            Float4 f = flux[i];
            float outflow = f.X + f.Y + f.Z + f.W;

            float inflow = 0f;
            if (x > 0) inflow += flux[i - 1].Y;          // left neighbour flowing right
            if (x < width - 1) inflow += flux[i + 1].X;  // right neighbour flowing left
            if (y > 0) inflow += flux[i - width].W;      // upper neighbour flowing down
            if (y < height - 1) inflow += flux[i + width].Z;

            water[i] = Hlsl.Max(0f, water[i] + dt * (inflow - outflow));
        }
    }

    /// <summary>
    /// Sediment pickup and deposition. Capacity rises with slope and flow speed, so material
    /// leaves steep fast ground and settles in slow flats — which is what carves valleys.
    /// </summary>
    [ThreadGroupSize(DefaultThreadGroupSizes.XY)]
    [GeneratedComputeShaderDescriptor]
    internal readonly partial struct ErodeDepositKernel(
        ReadWriteBuffer<float> terrain,
        ReadWriteBuffer<float> terrainNext,
        ReadWriteBuffer<float> water,
        ReadWriteBuffer<float> sediment,
        ReadWriteBuffer<Float4> flux,
        int width, int height,
        float capacity, float dissolve, float deposit,
        float minTilt, float channelThreshold, float seaLevel, float coastFloor, int protectCoast) : IComputeShader
    {
        public void Execute()
        {
            int x = ThreadIds.X, y = ThreadIds.Y;
            if (x >= width || y >= height) return;
            int i = y * width + x;

            float b = terrain[i];
            // Ensure sediment is non-negative; negative sediment causes run-away terrain lowering.
            float s = Hlsl.Max(0f, sediment[i]);

            // The seabed is left alone: eroding it would move the coastline, and CK3's
            // WATERLEVEL has to keep meaning what it did when the noise stage placed it.
            if (b <= seaLevel)
            {
                terrainNext[i] = b;
                sediment[i] = 0f;
                return;
            }

            float w = water[i];
            // Dry ground neither erodes nor receives sediment.
            if (w <= 0f)
            {
                terrainNext[i] = b;
                sediment[i] = s;
                return;
            }

            Float4 f = flux[i];
            float vx = 0f, vy = 0f;
            if (x > 0) vx += flux[i - 1].Y - f.X;
            if (x < width - 1) vx += f.Y - flux[i + 1].X;
            if (y > 0) vy += flux[i - width].W - f.Z;
            if (y < height - 1) vy += f.W - flux[i + width].Z;
            vx *= 0.5f; vy *= 0.5f;

            float speed = Hlsl.Sqrt(vx * vx + vy * vy);

            // Find lowest downhill neighbour height across 4-way connectivity to establish
            // local drainage base level and downstream gradient. This prevents checkerboard
            // central-difference decoupling and stops pits from excavating themselves.
            float minNeighbour = b;
            if (x > 0) minNeighbour = Hlsl.Min(minNeighbour, terrain[i - 1]);
            if (x < width - 1) minNeighbour = Hlsl.Min(minNeighbour, terrain[i + 1]);
            if (y > 0) minNeighbour = Hlsl.Min(minNeighbour, terrain[i - width]);
            if (y < height - 1) minNeighbour = Hlsl.Min(minNeighbour, terrain[i + width]);

            float downhillDrop = Hlsl.Max(0f, b - minNeighbour);
            float sinTilt = downhillDrop / Hlsl.Sqrt(1f + downhillDrop * downhillDrop);

            // Channel-initiation threshold on discharge.
            float discharge = Hlsl.Max(0f, speed - channelThreshold);
            float slopeFactor = Hlsl.Max(sinTilt, minTilt);

            // Stream Power capacity: driven by discharge and downhill slope.
            float c = capacity * slopeFactor * discharge;

            float newB, newS;
            if (c > s && downhillDrop > 0f)
            {
                float amount = dissolve * (c - s);

                // Never erode lower than the lowest outflow neighbour (stops pit-digging positive feedback loop),
                // and cap single-step incision rate for numerical stability.
                float maxErode = Hlsl.Min(amount, downhillDrop * 0.5f);
                maxErode = Hlsl.Min(maxErode, 0.15f);

                if (protectCoast != 0)
                {
                    maxErode = Hlsl.Min(maxErode, Hlsl.Max(0f, b - coastFloor));
                }
                else
                {
                    maxErode = Hlsl.Min(maxErode, Hlsl.Max(0f, b - seaLevel));
                }

                newB = b - maxErode;
                newS = s + maxErode;
            }
            else
            {
                float amount = deposit * (s - c);
                float maxDeposit = Hlsl.Min(amount, s);
                newB = b + maxDeposit;
                newS = s - maxDeposit;
            }

            if (protectCoast != 0) newB = Hlsl.Max(newB, coastFloor);

            terrainNext[i] = newB;
            sediment[i] = Hlsl.Max(0f, newS);
        }
    }

    /// <summary>
    /// Moves suspended sediment downstream by tracing the flow backwards a step and sampling
    /// where the material came from.
    /// </summary>
    [ThreadGroupSize(DefaultThreadGroupSizes.XY)]
    [GeneratedComputeShaderDescriptor]
    internal readonly partial struct AdvectSedimentKernel(
        ReadWriteBuffer<float> sediment,
        ReadWriteBuffer<float> sedimentNext,
        ReadWriteBuffer<float> water,
        ReadWriteBuffer<Float4> flux,
        int width, int height, float dt) : IComputeShader
    {
        public void Execute()
        {
            int x = ThreadIds.X, y = ThreadIds.Y;
            if (x >= width || y >= height) return;
            int i = y * width + x;

            Float4 f = flux[i];
            float qx = 0f, qy = 0f;
            if (x > 0) qx += flux[i - 1].Y - f.X;
            if (x < width - 1) qx += f.Y - flux[i + 1].X;
            if (y > 0) qy += flux[i - width].W - f.Z;
            if (y < height - 1) qy += f.W - flux[i + width].Z;
            qx *= 0.5f; qy *= 0.5f;

            float depth = Hlsl.Max(water[i], 1e-4f);
            float vx = qx / depth;
            float vy = qy / depth;

            float sx = x - Hlsl.Clamp(vx * dt, -1f, 1f);
            float sy = y - Hlsl.Clamp(vy * dt, -1f, 1f);

            sx = Hlsl.Clamp(sx, 0f, width - 1.001f);
            sy = Hlsl.Clamp(sy, 0f, height - 1.001f);

            int x0 = (int)Hlsl.Floor(sx);
            int y0 = (int)Hlsl.Floor(sy);
            int x1 = Hlsl.Min(x0 + 1, width - 1);
            int y1 = Hlsl.Min(y0 + 1, height - 1);
            float tx = sx - x0;
            float ty = sy - y0;

            float a = sediment[y0 * width + x0];
            float bb = sediment[y0 * width + x1];
            float c = sediment[y1 * width + x0];
            float d = sediment[y1 * width + x1];

            float top = a + (bb - a) * tx;
            float bottom = c + (d - c) * tx;

            // Ensure advected sediment is non-negative
            sedimentNext[i] = Hlsl.Max(0f, top + (bottom - top) * ty);
        }
    }

    /// <summary>Buffer copy, used to resolve the sediment advection ping-pong.</summary>
    [ThreadGroupSize(DefaultThreadGroupSizes.XY)]
    [GeneratedComputeShaderDescriptor]
    internal readonly partial struct CopyKernel(
        ReadWriteBuffer<float> source,
        ReadWriteBuffer<float> destination,
        int width, int height) : IComputeShader
    {
        public void Execute()
        {
            int x = ThreadIds.X, y = ThreadIds.Y;
            if (x >= width || y >= height) return;
            int i = y * width + x;
            destination[i] = source[i];
        }
    }

    /// <summary>Evaporation, which settles sediment as water volume decreases.</summary>
    [ThreadGroupSize(DefaultThreadGroupSizes.XY)]
    [GeneratedComputeShaderDescriptor]
    internal readonly partial struct EvaporateKernel(
        ReadWriteBuffer<float> water,
        ReadWriteBuffer<float> sediment,
        ReadWriteBuffer<float> terrain,
        int width, int height, float retain, float seaLevel, float coastFloor, int protectCoast) : IComputeShader
    {
        public void Execute()
        {
            int x = ThreadIds.X, y = ThreadIds.Y;
            if (x >= width || y >= height) return;
            int i = y * width + x;

            float w = water[i];
            if (w <= 0f) return;

            float newW = w * retain;
            water[i] = newW;

            // When water evaporates, deposit the portion of sediment that can no longer stay suspended
            float s = Hlsl.Max(0f, sediment[i]);
            float evaporatedFraction = 1f - retain;
            float depositAmount = s * evaporatedFraction;

            if (depositAmount > 0f && terrain[i] > seaLevel)
            {
                float newB = terrain[i] + depositAmount;
                if (protectCoast != 0) newB = Hlsl.Max(newB, coastFloor);
                terrain[i] = newB;
                sediment[i] = Hlsl.Max(0f, s - depositAmount);
            }
        }
    }

    /// <summary>
    /// Thermal weathering: slopes steeper than the talus angle shed material to their lower neighbours.
    /// </summary>
    [ThreadGroupSize(DefaultThreadGroupSizes.XY)]
    [GeneratedComputeShaderDescriptor]
    internal readonly partial struct ThermalKernel(
        ReadWriteBuffer<float> terrain,
        ReadWriteBuffer<float> terrainNext,
        int width, int height, float talus, float rate, float seaLevel, float coastFloor, int protectCoast) : IComputeShader
    {
        public void Execute()
        {
            int x = ThreadIds.X, y = ThreadIds.Y;
            if (x >= width || y >= height) return;
            int i = y * width + x;

            float b = terrain[i];
            if (b <= seaLevel) { terrainNext[i] = b; return; }

            float net = 0f;

            for (int dy = -1; dy <= 1; dy++)
            {
                for (int dx = -1; dx <= 1; dx++)
                {
                    if (dx == 0 && dy == 0) continue;

                    int nx = x + dx, ny = y + dy;
                    if (nx < 0 || ny < 0 || nx >= width || ny >= height) continue;

                    float bn = terrain[ny * width + nx];
                    if (bn <= seaLevel) continue;

                    float dist = (dx != 0 && dy != 0) ? 1.41421356f : 1f;
                    float limit = talus * dist;

                    if (bn - b > limit) net += (bn - b - limit);
                    else if (b - bn > limit) net -= (b - bn - limit);
                }
            }

            float result = b + rate * net * 0.125f;
            if (protectCoast != 0) result = Hlsl.Max(result, coastFloor);
            terrainNext[i] = result;
        }
    }
}