#nullable enable
using System;

namespace FilmSenseStudio.SystemModel;

/// <summary>4×4 matrices stored row-major in 16 values, as the System Model's instrument matrices are.</summary>
public static class Matrix4
{
    /// <summary>
    /// The inverse of <paramref name="a"/> (Gauss-Jordan with partial pivoting), or null when it is singular: a pivot
    /// below 1e-12 of the largest element, or a non-finite element.
    /// </summary>
    public static double[]? Invert(double[] a)
    {
        var m = new double[4, 8];
        double scale = 0;
        for (int i = 0; i < 4; i++)
            for (int j = 0; j < 4; j++)
            {
                double v = a[4 * i + j];
                if (!double.IsFinite(v)) return null;
                m[i, j] = v;
                scale = Math.Max(scale, Math.Abs(v));
            }
        if (scale == 0) return null;
        for (int i = 0; i < 4; i++) m[i, 4 + i] = 1;

        for (int col = 0; col < 4; col++)
        {
            int pivot = col;
            for (int r = col + 1; r < 4; r++)
                if (Math.Abs(m[r, col]) > Math.Abs(m[pivot, col])) pivot = r;
            if (Math.Abs(m[pivot, col]) < 1e-12 * scale) return null;
            if (pivot != col)
                for (int k = 0; k < 8; k++) (m[col, k], m[pivot, k]) = (m[pivot, k], m[col, k]);

            double d = m[col, col];
            for (int k = 0; k < 8; k++) m[col, k] /= d;
            for (int r = 0; r < 4; r++)
            {
                if (r == col || m[r, col] == 0) continue;
                double f = m[r, col];
                for (int k = 0; k < 8; k++) m[r, k] -= f * m[col, k];
            }
        }

        var inv = new double[16];
        for (int i = 0; i < 4; i++)
            for (int j = 0; j < 4; j++) inv[4 * i + j] = m[i, 4 + j];
        return inv;
    }
}
