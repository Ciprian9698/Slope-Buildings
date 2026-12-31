using System;
using Unity.Mathematics;

namespace SlopeBuildings
{
    public static class SlopeGradeMath
    {
        public const float MaximumGrade = SlopeSettings.MaximumPreparedGrade;

        // Constrained least squares among planes through the access anchor.
        // This is not a global earthworks optimum among arbitrary surfaces.
        public static bool FitAnchoredPlane(float3[] samples, float3 anchor,
            float limit, out float2 gradient)
        {
            gradient = default;
            if (samples == null || samples.Length < 3 || !math.all(math.isfinite(anchor))
                || !math.isfinite(limit) || limit <= 0f) return false;
            double xx = 0, xz = 0, zz = 0, xy = 0, zy = 0;
            foreach (float3 sample in samples)
            {
                if (!math.all(math.isfinite(sample))) return false;
                float3 p = sample - anchor;
                xx += (double)p.x * p.x; xz += (double)p.x * p.z;
                zz += (double)p.z * p.z; xy += (double)p.x * p.y; zy += (double)p.z * p.y;
            }
            if (xx * zz - xz * xz <= 1e-8) return false;
            gradient = Solve(xx, xz, zz, xy, zy, 0);
            if (math.length(gradient) <= limit) return true;
            double lo = 0, hi = Math.Max(xx + zz, 1);
            while (math.length(Solve(xx, xz, zz, xy, zy, hi)) > limit) hi *= 2;
            for (int i = 0; i < 64; i++)
            {
                double mid = (lo + hi) * .5;
                if (math.length(Solve(xx, xz, zz, xy, zy, mid)) > limit) lo = mid;
                else hi = mid;
            }
            gradient = Solve(xx, xz, zz, xy, zy, hi);
            return math.all(math.isfinite(gradient));
        }

        private static float2 Solve(double xx, double xz, double zz, double xy, double zy, double lambda)
        {
            double determinant = (xx + lambda) * (zz + lambda) - xz * xz;
            return new float2((float)((xy * (zz + lambda) - zy * xz) / determinant),
                (float)((zy * (xx + lambda) - xy * xz) / determinant));
        }

        public static float PlaneHeight(float2 position, float3 anchor, float2 gradient) =>
            anchor.y + math.dot(position - anchor.xz, gradient);

        // Compact support, quintic fade: zero first/second derivative at ends.
        public static float Weight(float2 p, float2 innerMin, float2 innerMax, float2 outerMin, float2 outerMax)
        {
            if (math.any(p <= outerMin) || math.any(p >= outerMax)) return 0f;
            float2 low = math.saturate((innerMin - p) / math.max(innerMin - outerMin, new float2(1e-5f)));
            float2 high = math.saturate((p - innerMax) / math.max(outerMax - innerMax, new float2(1e-5f)));
            float t = math.cmax(math.max(low, high));
            return 1f - t * t * t * (t * (t * 6f - 15f) + 10f);
        }

        // Bound the gradient everywhere in a bilinear heightmap cell, including
        // diagonals. The two derivative extrema can occur at different corners.
        public static float CellGrade(float a, float b, float c, float d, float2 spacing)
        {
            float2 dx = new float2(b - a, d - c) / spacing.x;
            float2 dz = new float2(c - a, d - b) / spacing.y;
            return math.sqrt(math.max(dx.x * dx.x, dx.y * dx.y)
                + math.max(dz.x * dz.x, dz.y * dz.y));
        }
    }
}

