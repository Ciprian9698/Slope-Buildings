using System;
using Unity.Mathematics;

namespace SlopeBuildings
{
    /// <summary>Robust plane fit and an entrance-pivoted render transform.</summary>
    public static class SlopeVisualMath
    {
        public static bool FitPlane(float3[] samples, out float2 gradient)
        {
            gradient = float2.zero;
            if (samples == null || samples.Length < 9) return false;
            var weights = new float[samples.Length];
            var residuals = new float[samples.Length];
            for (int i = 0; i < samples.Length; i++)
            {
                if (!math.all(math.isfinite(samples[i]))) return false;
                weights[i] = 1f;
            }
            for (int pass = 0; pass < 4; pass++)
            {
                float total = 0f;
                float3 mean = float3.zero;
                for (int i = 0; i < samples.Length; i++)
                {
                    total += weights[i];
                    mean += weights[i] * samples[i];
                }
                mean /= total;
                float xx = 0f, xz = 0f, zz = 0f, xy = 0f, zy = 0f;
                for (int i = 0; i < samples.Length; i++)
                {
                    float3 d = samples[i] - mean;
                    float w = weights[i];
                    xx += w * d.x * d.x; xz += w * d.x * d.z;
                    zz += w * d.z * d.z; xy += w * d.x * d.y; zy += w * d.z * d.y;
                }
                float det = xx * zz - xz * xz;
                if (!math.isfinite(det) || det <= 1e-6f) return false;
                gradient = new float2(zz * xy - xz * zy, xx * zy - xz * xy) / det;
                if (!math.all(math.isfinite(gradient))) return false;
                for (int i = 0; i < samples.Length; i++)
                    residuals[i] = math.abs(samples[i].y - mean.y - math.dot(gradient, samples[i].xz - mean.xz));
                var sorted = (float[])residuals.Clone();
                Array.Sort(sorted);
                // Robust Huber weights; 5cm floor avoids amplifying heightmap quantisation.
                float scale = math.max(0.05f, 1.4826f * sorted[sorted.Length / 2]);
                for (int i = 0; i < samples.Length; i++)
                    weights[i] = math.min(1f, 1.5f * scale / math.max(residuals[i], 1e-6f));
            }
            return true;
        }

        public static quaternion Rotation(quaternion yaw, float2 gradient, float maxRadians)
        {
            float length = math.length(gradient);
            float limit = math.tan(maxRadians);
            if (length > limit) gradient *= limit / length;
            float3 forward = math.mul(yaw, new float3(0f, 0f, 1f));
            forward.y = math.dot(gradient, forward.xz);
            return quaternion.LookRotationSafe(forward, math.normalize(new float3(-gradient.x, 1f, -gradient.y)));
        }

        public static float3 PivotPosition(float3 position, quaternion original, quaternion visual, float3 pivot) =>
            pivot - math.mul(visual, math.mul(math.inverse(original), pivot - position));

        public static float MaxResidual(float3[] samples, float3 position, quaternion rotation)
        {
            float3 up = math.mul(rotation, math.up());
            if (up.y <= 0.01f) return float.PositiveInfinity;
            float2 gradient = -up.xz / up.y;
            float result = 0f;
            foreach (float3 sample in samples)
                result = math.max(result, math.abs(sample.y - position.y - math.dot(gradient, sample.xz - position.xz)));
            return result;
        }
    }
}
