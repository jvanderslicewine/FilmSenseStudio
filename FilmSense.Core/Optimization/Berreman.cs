#nullable disable
using System;
using System.Numerics;

namespace FilmSenseStudio.Optimization;

/// <summary>
/// Berreman's 4×4 method for layers with any dielectric tensor (D. W. Berreman, J. Opt. Soc. Am. 62, 502 (1972);
/// M. Schubert, Phys. Rev. B 53, 4265 (1996)): the forward model of samples with in-plane anisotropy, where p and s
/// light convert into each other and the 2×2 transfer matrices of <see cref="Optimize"/> no longer apply.
/// <para>
/// In a homogeneous layer the tangential fields Ψ = (Ex, Ey, Hx, Hy) obey dΨ/dz = i·k0·Δ·Ψ (z into the sample, x in the
/// plane of incidence, H in units of E). Δ's four eigenvectors are the layer's waves: two travelling (or decaying)
/// down, two up, each with its own normalized wavevector q. A stack is solved as a scattering matrix (reflection and
/// transmission blocks for light arriving from above and from below), built up from the bottom interface with the
/// Redheffer star product, so that only decaying exponentials are ever multiplied (the plain transfer-matrix product
/// overflows for a thick absorbing layer).
/// </para>
/// <para>
/// Conventions inside this class: time factor e^(−iωt), ε = (n + ik)², Im q &gt; 0 for a wave decaying into the sample.
/// The rest of the app uses N = n − ik (e^(+iωt)), so callers hand in the complex conjugate of their tensors and
/// conjugate the coherency that comes back (<see cref="ToMueller"/> does the latter). Wave amplitudes are ordered
/// (s, p); the reflected p direction is the one for which rp = −rs at normal incidence, as in the 2×2 model.
/// </para>
/// </summary>
internal static class Berreman
{
    /// <summary>A 2×2 complex matrix [[A, B], [C, D]].</summary>
    internal readonly struct J2
    {
        public readonly Complex A, B, C, D;

        public J2(Complex a, Complex b, Complex c, Complex d) { A = a; B = b; C = c; D = d; }

        public static readonly J2 Identity = new(Complex.One, Complex.Zero, Complex.Zero, Complex.One);
        public static readonly J2 Zero = new(Complex.Zero, Complex.Zero, Complex.Zero, Complex.Zero);

        public static J2 operator *(in J2 x, in J2 y) => new(
            x.A * y.A + x.B * y.C, x.A * y.B + x.B * y.D,
            x.C * y.A + x.D * y.C, x.C * y.B + x.D * y.D);

        public static J2 operator +(in J2 x, in J2 y) => new(x.A + y.A, x.B + y.B, x.C + y.C, x.D + y.D);

        /// <summary>diag(l0, l1) · this.</summary>
        public J2 ScaleRows(Complex l0, Complex l1) => new(A * l0, B * l0, C * l1, D * l1);

        /// <summary>this · diag(r0, r1).</summary>
        public J2 ScaleColumns(Complex r0, Complex r1) => new(A * r0, B * r1, C * r0, D * r1);

        /// <summary>(I − this)⁻¹.</summary>
        public J2 OneMinusInverse()
        {
            Complex a = Complex.One - A, d = Complex.One - D;
            Complex det = a * d - B * C;
            return new J2(d / det, B / det, C / det, a / det);
        }

        public bool IsFinite => Fin(A) && Fin(B) && Fin(C) && Fin(D);

        private static bool Fin(Complex z) => double.IsFinite(z.Real) && double.IsFinite(z.Imaginary);
    }

    /// <summary>How a medium's waves are found.</summary>
    internal enum MediumKind : byte
    {
        /// <summary>Isotropic: ε = Exx.</summary>
        Isotropic,

        /// <summary>Uniaxial with the optic axis along the surface normal: ordinary ε = Exx, extraordinary ε = Ezz.</summary>
        UniaxialNormal,

        /// <summary>Any (symmetric) tensor: eigenvectors of Δ, numerically.</summary>
        General,
    }

    /// <summary>One homogeneous medium at one wavelength: its dielectric tensor (symmetric; this class's convention,
    /// see the class remarks) and, for a film, its thickness in nm.</summary>
    internal struct Medium
    {
        public MediumKind Kind;
        public Complex Exx, Exy, Exz, Eyy, Eyz, Ezz;
        public double Thickness;
    }

    /// <summary>A medium's four waves: columns 0, 1 travel down (into the sample), 2, 3 up; rows Ex, Ey, Hx, Hy.
    /// <see cref="Q"/> holds their normalized z-wavevectors (kz/k0).</summary>
    internal sealed class Modes
    {
        public readonly Complex[] V = new Complex[16];   // V[row * 4 + column]
        public readonly Complex[] Q = new Complex[4];

        /// <summary>The two down waves have the same q (isotropic, or along an optic axis): they travel in step.</summary>
        public bool Degenerate;
    }

    /// <summary>Work arrays for one thread (the solver allocates nothing per call once these exist).</summary>
    internal sealed class Scratch
    {
        public readonly Complex[,] H = new Complex[4, 4];
        public readonly Complex[,] B = new Complex[4, 4];
        public readonly Complex[] Hv = new Complex[4];
        public readonly Complex[] RotC = new Complex[3], RotS = new Complex[3];
        public readonly Complex[] Eig = new Complex[4];
        public readonly Complex[] Lu = new Complex[16];
        public readonly Complex[] Rhs = new Complex[16];
        public readonly Complex[] Vec = new Complex[8];
        public readonly Complex[] K1 = new Complex[16], K2 = new Complex[16], K3 = new Complex[16], K4 = new Complex[16];
        public Modes[] Pool = Array.Empty<Modes>();

        /// <summary>At least <paramref name="count"/> mode sets, reused between calls.</summary>
        public Modes[] ModesFor(int count)
        {
            if (Pool.Length < count)
            {
                var grown = new Modes[count];
                Array.Copy(Pool, grown, Pool.Length);
                for (int i = Pool.Length; i < count; i++) grown[i] = new Modes();
                Pool = grown;
            }
            return Pool;
        }
    }

    /// <summary>√z with Im ≥ 0 (and Re ≥ 0 when real): the z-wavevector of a wave going, or decaying, down.</summary>
    internal static Complex SqrtDown(Complex z)
    {
        var s = Complex.Sqrt(z);
        return s.Imaginary < 0 || (s.Imaginary == 0 && s.Real < 0) ? -s : s;
    }

    // ---------------------------------------------------------------- the waves of one medium

    /// <summary>Fills <paramref name="m"/> with the medium's waves for the in-plane wavevector <paramref name="K"/>
    /// (kx/k0 = n_ambient·sin(angle of incidence)). False when the numerical solution failed.</summary>
    internal static bool SolveModes(in Medium medium, Complex K, Modes m, Scratch w)
    {
        switch (medium.Kind)
        {
            case MediumKind.Isotropic:
                SetSeparable(m, medium.Exx, medium.Exx, K);
                return true;
            case MediumKind.UniaxialNormal:
                SetSeparable(m, medium.Exx, medium.Ezz, K);
                return true;
            default:
                return SetGeneral(m, medium, K, w);
        }
    }

    /// <summary>Closed-form s and p waves of a medium that is isotropic in the surface plane (ordinary ε
    /// <paramref name="eo"/>) with ε <paramref name="ez"/> along the normal. Column order s, p. The up-going p wave
    /// takes the sign for which rp = −rs at normal incidence.</summary>
    private static void SetSeparable(Modes m, Complex eo, Complex ez, Complex K)
    {
        Complex n = SqrtDown(eo);
        Complex qs = SqrtDown(eo - K * K);
        Complex qp = eo == ez ? qs : SqrtDown(eo * (Complex.One - K * K / ez));
        var v = m.V;
        Array.Clear(v, 0, 16);
        // s: E along y; Hx = −q·Ey going down, +q·Ey going up
        v[1 * 4 + 0] = Complex.One; v[2 * 4 + 0] = -qs;
        v[1 * 4 + 2] = Complex.One; v[2 * 4 + 2] = qs;
        // p: Ex = q/n, Hy = n going down; Ex = −q/n, Hy = n going up
        v[0 * 4 + 1] = qp / n; v[3 * 4 + 1] = n;
        v[0 * 4 + 3] = -qp / n; v[3 * 4 + 3] = n;
        m.Q[0] = qs; m.Q[1] = qp; m.Q[2] = -qs; m.Q[3] = -qp;
        m.Degenerate = eo == ez;
    }

    /// <summary>Berreman's Δ for a symmetric tensor.</summary>
    private static void FillDelta(Complex[,] d, in Medium e, Complex K)
    {
        Array.Clear(d, 0, 16);
        Complex e33 = e.Ezz;
        d[0, 0] = -K * e.Exz / e33; d[0, 1] = -K * e.Eyz / e33; d[0, 3] = Complex.One - K * K / e33;
        d[1, 2] = -Complex.One;
        d[2, 0] = e.Eyz * e.Exz / e33 - e.Exy; d[2, 1] = K * K - e.Eyy + e.Eyz * e.Eyz / e33; d[2, 3] = K * e.Eyz / e33;
        d[3, 0] = e.Exx - e.Exz * e.Exz / e33; d[3, 1] = e.Exy - e.Exz * e.Eyz / e33; d[3, 3] = -K * e.Exz / e33;
    }

    /// <summary>
    /// Waves of a general medium: eigenvalues of Δ by shifted QR, eigenvectors as null vectors of Δ − q. A pair of
    /// (nearly) equal eigenvalues is treated as one double eigenvalue with a two-dimensional null space at the pair's
    /// mean: split by rounding, its halves are good only to the square root of the rounding error. Down or up is decided
    /// by the sign of Im q, or of the energy flux along z when q is (numerically) real.
    /// </summary>
    private static bool SetGeneral(Modes m, in Medium medium, Complex K, Scratch w)
    {
        var d = w.H;
        FillDelta(d, medium, K);
        var a = w.B;
        Array.Copy(d, a, 16);                    // EigenValues overwrites its matrix
        var q = w.Eig;
        if (!EigenValues(d, q, w)) return false;

        Span<bool> used = stackalloc bool[4];
        int nd = 0, nu = 0;
        var vec = w.Vec;
        bool degenerate = false;
        for (int i = 0; i < 4; i++)
        {
            if (used[i]) continue;
            used[i] = true;
            int partner = -1;
            for (int j = i + 1; j < 4; j++)
                if (!used[j] && (q[i] - q[j]).Magnitude < 1e-6 * (1 + q[i].Magnitude)) { partner = j; break; }

            Complex qq;
            int count;
            if (partner >= 0)
            {
                used[partner] = true;
                qq = (q[i] + q[partner]) / 2;
                NullSpace2(a, qq, vec, w);
                count = 2;
            }
            else
            {
                qq = q[i];
                NullVector(a, qq, vec, w);
                count = 1;
            }

            bool down = Math.Abs(qq.Imaginary) > 1e-7 * (1 + qq.Magnitude)
                ? qq.Imaginary > 0
                : (vec[0] * Complex.Conjugate(vec[3]) - vec[1] * Complex.Conjugate(vec[2])).Real > 0;
            for (int c = 0; c < count; c++)
            {
                int col;
                if (down) { if (nd == 2) return false; col = nd++; }
                else { if (nu == 2) return false; col = 2 + nu++; }
                for (int r = 0; r < 4; r++) m.V[r * 4 + col] = vec[c * 4 + r];
                m.Q[col] = qq;
            }
            if (count == 2 && down) degenerate = true;
        }
        m.Degenerate = degenerate;
        return nd == 2 && nu == 2;
    }

    /// <summary>Eigenvalues of the 4×4 matrix <paramref name="h"/> (overwritten): Householder reduction to Hessenberg
    /// form, then shifted QR with deflation. A double eigenvalue with two eigenvectors comes out accurate to rounding,
    /// which the roots of the characteristic polynomial do not.</summary>
    private static bool EigenValues(Complex[,] h, Complex[] eig, Scratch w)
    {
        const int n = 4;
        var v = w.Hv;
        for (int k = 0; k < n - 2; k++)
        {
            double alpha = 0;
            for (int i = k + 1; i < n; i++) alpha += SqMag(h[i, k]);
            alpha = Math.Sqrt(alpha);
            if (alpha < 1e-300) continue;
            Complex x0 = h[k + 1, k];
            double x0m = x0.Magnitude;
            Complex phase = x0m > 0 ? x0 / x0m : Complex.One;
            for (int i = 0; i < n; i++) v[i] = i > k ? h[i, k] : Complex.Zero;
            v[k + 1] += phase * alpha;
            double vn = 0;
            for (int i = k + 1; i < n; i++) vn += SqMag(v[i]);
            if (vn < 1e-300) continue;
            for (int j = 0; j < n; j++)
            {
                Complex s = Complex.Zero;
                for (int i = k + 1; i < n; i++) s += Complex.Conjugate(v[i]) * h[i, j];
                s *= 2 / vn;
                for (int i = k + 1; i < n; i++) h[i, j] -= v[i] * s;
            }
            for (int i = 0; i < n; i++)
            {
                Complex s = Complex.Zero;
                for (int j = k + 1; j < n; j++) s += h[i, j] * v[j];
                s *= 2 / vn;
                for (int j = k + 1; j < n; j++) h[i, j] -= s * Complex.Conjugate(v[j]);
            }
        }

        double norm = 0;
        for (int i = 0; i < n; i++) for (int j = 0; j < n; j++) norm = Math.Max(norm, h[i, j].Magnitude);
        var rc = w.RotC;
        var rs = w.RotS;
        int hi = n - 1, iter = 0;
        while (hi >= 0)
        {
            if (hi == 0) { eig[0] = h[0, 0]; break; }
            int l = hi;
            while (l > 0)
            {
                double s = h[l - 1, l - 1].Magnitude + h[l, l].Magnitude;
                if (s == 0) s = norm;
                if (h[l, l - 1].Magnitude <= 1e-16 * s) { h[l, l - 1] = Complex.Zero; break; }
                l--;
            }
            if (l == hi) { eig[hi] = h[hi, hi]; hi--; iter = 0; continue; }
            if (++iter > 500) return false;

            // Wilkinson shift: the eigenvalue of the trailing 2×2 nearer its last element
            Complex a = h[hi - 1, hi - 1], b = h[hi - 1, hi], c = h[hi, hi - 1], dd = h[hi, hi];
            Complex half = (a + dd) / 2, disc = Complex.Sqrt((a - dd) * (a - dd) / 4 + b * c);
            Complex mu1 = half + disc, mu2 = half - disc;
            Complex mu = (mu1 - dd).Magnitude < (mu2 - dd).Magnitude ? mu1 : mu2;
            if (iter % 11 == 0) mu += h[hi, hi - 1].Magnitude;   // exceptional shift

            for (int k = l; k <= hi; k++) h[k, k] -= mu;
            for (int k = l; k < hi; k++)
            {
                Complex x = h[k, k], y = h[k + 1, k];
                double r = Math.Sqrt(SqMag(x) + SqMag(y));
                Complex cc = r == 0 ? Complex.One : x / r, ss = r == 0 ? Complex.Zero : y / r;
                for (int j = k; j <= hi; j++)
                {
                    Complex t1 = h[k, j], t2 = h[k + 1, j];
                    h[k, j] = Complex.Conjugate(cc) * t1 + Complex.Conjugate(ss) * t2;
                    h[k + 1, j] = -ss * t1 + cc * t2;
                }
                rc[k - l] = cc;
                rs[k - l] = ss;
            }
            for (int k = l; k < hi; k++)
            {
                Complex cc = rc[k - l], ss = rs[k - l];
                for (int i = l; i <= hi; i++)
                {
                    Complex t1 = h[i, k], t2 = h[i, k + 1];
                    h[i, k] = t1 * cc + t2 * ss;
                    h[i, k + 1] = -t1 * Complex.Conjugate(ss) + t2 * Complex.Conjugate(cc);
                }
            }
            for (int k = l; k <= hi; k++) h[k, k] += mu;
        }
        return true;
    }

    private static double SqMag(Complex z) => z.Real * z.Real + z.Imaginary * z.Imaginary;

    /// <summary>The null vector of (A − q) for a simple eigenvalue: the largest column of the adjugate, normalized,
    /// into vec[0..3].</summary>
    private static void NullVector(Complex[,] a, Complex q, Complex[] vec, Scratch w)
    {
        var b = w.H;
        Array.Copy(a, b, 16);
        for (int i = 0; i < 4; i++) b[i, i] -= q;
        double best = -1;
        Span<Complex> col = stackalloc Complex[4];
        for (int j = 0; j < 4; j++)
        {
            double nn = 0;
            for (int i = 0; i < 4; i++)
            {
                col[i] = ((i + j) % 2 == 0 ? 1 : -1) * Minor3(b, j, i);   // adj[i, j] = cofactor[j, i]
                nn += SqMag(col[i]);
            }
            if (nn > best)
            {
                best = nn;
                double s = Math.Sqrt(nn);
                for (int i = 0; i < 4; i++) vec[i] = s > 0 ? col[i] / s : Complex.Zero;
            }
        }
    }

    private static Complex Minor3(Complex[,] a, int row, int col)
    {
        Span<int> r = stackalloc int[3];
        Span<int> c = stackalloc int[3];
        for (int i = 0, k = 0; i < 4; i++) if (i != row) r[k++] = i;
        for (int j = 0, k = 0; j < 4; j++) if (j != col) c[k++] = j;
        return a[r[0], c[0]] * (a[r[1], c[1]] * a[r[2], c[2]] - a[r[1], c[2]] * a[r[2], c[1]])
             - a[r[0], c[1]] * (a[r[1], c[0]] * a[r[2], c[2]] - a[r[1], c[2]] * a[r[2], c[0]])
             + a[r[0], c[2]] * (a[r[1], c[0]] * a[r[2], c[1]] - a[r[1], c[1]] * a[r[2], c[0]]);
    }

    /// <summary>Two vectors spanning the null space of (A − q) for a double eigenvalue (elimination with complete
    /// pivoting), normalized, into vec[0..3] and vec[4..7].</summary>
    private static void NullSpace2(Complex[,] a, Complex q, Complex[] vec, Scratch w)
    {
        var b = w.H;
        Array.Copy(a, b, 16);
        for (int i = 0; i < 4; i++) b[i, i] -= q;
        Span<int> col = stackalloc int[4] { 0, 1, 2, 3 };
        for (int k = 0; k < 2; k++)
        {
            int pr = k, pc = k;
            double best = -1;
            for (int r = k; r < 4; r++)
                for (int c = k; c < 4; c++)
                {
                    double mag = b[r, c].Magnitude;
                    if (mag > best) { best = mag; pr = r; pc = c; }
                }
            for (int c = 0; c < 4; c++) (b[k, c], b[pr, c]) = (b[pr, c], b[k, c]);
            for (int r = 0; r < 4; r++) (b[r, k], b[r, pc]) = (b[r, pc], b[r, k]);
            (col[k], col[pc]) = (col[pc], col[k]);
            for (int r = 0; r < 4; r++)
            {
                if (r == k) continue;
                Complex f = b[r, k] / b[k, k];
                for (int c = 0; c < 4; c++) b[r, c] -= f * b[k, c];
            }
        }
        // rows 0, 1 now read x_k·b[k,k] + b[k,2]·y2 + b[k,3]·y3 = 0; the free variables are columns 2 and 3
        for (int f = 0; f < 2; f++)
        {
            for (int i = 0; i < 4; i++) vec[f * 4 + i] = Complex.Zero;
            vec[f * 4 + col[2 + f]] = Complex.One;
            for (int k = 0; k < 2; k++) vec[f * 4 + col[k]] = -b[k, 2 + f] / b[k, k];
            double nn = 0;
            for (int i = 0; i < 4; i++) nn += SqMag(vec[f * 4 + i]);
            nn = Math.Sqrt(nn);
            for (int i = 0; i < 4; i++) vec[f * 4 + i] /= nn;
        }
    }

    // ---------------------------------------------------------------- scattering matrices

    /// <summary>
    /// Scattering blocks of the interface between medium <paramref name="a"/> (above) and <paramref name="b"/> (below),
    /// from the continuity of Ψ: r (down in a → up in a), t (down in a → down in b) and, with <paramref name="all"/>,
    /// tp (up in b → up in a) and rp (up in b → down in b).
    /// </summary>
    private static bool Interface(Modes a, Modes b, bool all, Scratch w, out J2 r, out J2 t, out J2 tp, out J2 rp)
    {
        // [a.up | −b.down]·(up in a; down in b) = −a.down·(incident from above) + b.up·(incident from below)
        var lu = w.Lu;
        var rhs = w.Rhs;
        for (int row = 0; row < 4; row++)
        {
            lu[row * 4 + 0] = a.V[row * 4 + 2];
            lu[row * 4 + 1] = a.V[row * 4 + 3];
            lu[row * 4 + 2] = -b.V[row * 4 + 0];
            lu[row * 4 + 3] = -b.V[row * 4 + 1];
            rhs[row * 4 + 0] = -a.V[row * 4 + 0];
            rhs[row * 4 + 1] = -a.V[row * 4 + 1];
            rhs[row * 4 + 2] = b.V[row * 4 + 2];
            rhs[row * 4 + 3] = b.V[row * 4 + 3];
        }
        if (!Solve4(lu, rhs, all ? 4 : 2))
        {
            r = t = tp = rp = J2.Zero;
            return false;
        }
        r = new J2(rhs[0], rhs[1], rhs[4], rhs[5]);
        t = new J2(rhs[8], rhs[9], rhs[12], rhs[13]);
        tp = all ? new J2(rhs[2], rhs[3], rhs[6], rhs[7]) : J2.Zero;
        rp = all ? new J2(rhs[10], rhs[11], rhs[14], rhs[15]) : J2.Zero;
        return true;
    }

    /// <summary>Solves a·x = b in place for the first <paramref name="columns"/> columns of b (both 4×4, row-major),
    /// by elimination with partial pivoting. False for a singular matrix.</summary>
    private static bool Solve4(Complex[] a, Complex[] b, int columns)
    {
        for (int k = 0; k < 4; k++)
        {
            int p = k;
            double best = SqMag(a[k * 4 + k]);
            for (int r = k + 1; r < 4; r++)
            {
                double mag = SqMag(a[r * 4 + k]);
                if (mag > best) { best = mag; p = r; }
            }
            if (!(best > 0)) return false;
            if (p != k)
            {
                for (int c = 0; c < 4; c++) (a[k * 4 + c], a[p * 4 + c]) = (a[p * 4 + c], a[k * 4 + c]);
                for (int c = 0; c < columns; c++) (b[k * 4 + c], b[p * 4 + c]) = (b[p * 4 + c], b[k * 4 + c]);
            }
            Complex inv = Complex.One / a[k * 4 + k];
            for (int r = k + 1; r < 4; r++)
            {
                Complex f = a[r * 4 + k] * inv;
                if (f == Complex.Zero) continue;
                for (int c = k + 1; c < 4; c++) a[r * 4 + c] -= f * a[k * 4 + c];
                for (int c = 0; c < columns; c++) b[r * 4 + c] -= f * b[k * 4 + c];
            }
        }
        for (int c = 0; c < columns; c++)
            for (int r = 3; r >= 0; r--)
            {
                Complex s = b[r * 4 + c];
                for (int j = r + 1; j < 4; j++) s -= a[r * 4 + j] * b[j * 4 + c];
                b[r * 4 + c] = s / a[r * 4 + r];
            }
        return true;
    }

    /// <summary>
    /// Scattering matrix of a coherent stack: modes[0] is the medium above, modes[1..count] the films from the top down
    /// (thicknesses in <paramref name="thickness"/>, same indices, nm), modes[count + 1] the medium below. r and t are
    /// for light arriving from above; with <paramref name="all"/>, tp and rp for light arriving from below. Amplitudes
    /// are referred to the top and the bottom interface. False when an interface could not be solved.
    /// </summary>
    internal static bool StackScattering(Modes[] modes, double[] thickness, int count, double k0, bool all, Scratch w,
        out J2 r, out J2 t, out J2 tp, out J2 rp)
    {
        if (!Interface(modes[count], modes[count + 1], all, w, out r, out t, out tp, out rp)) return false;
        for (int k = count; k >= 1; k--)
        {
            // through film k: the down waves decay from its top to its bottom, the up waves from bottom to top
            var q = modes[k].Q;
            double d = thickness[k];
            Complex ed0 = Phase(q[0], k0 * d), ed1 = Phase(q[1], k0 * d);
            Complex eu0 = Phase(-q[2], k0 * d), eu1 = Phase(-q[3], k0 * d);
            J2 rl = r.ScaleRows(eu0, eu1).ScaleColumns(ed0, ed1);
            J2 tl = t.ScaleColumns(ed0, ed1);

            // the interface above (U) star the propagated stack below (L): all four of U's blocks enter r and t
            if (!Interface(modes[k - 1], modes[k], true, w, out J2 ri, out J2 ti, out J2 tpi, out J2 rpi)) return false;
            J2 d1 = (rpi * rl).OneMinusInverse();
            J2 d1ti = d1 * ti;
            if (all)
            {
                J2 tpl = tp.ScaleRows(eu0, eu1);
                J2 d1rpi = d1 * rpi;
                rp = rp + tl * d1rpi * tpl;
                tp = tpi * (J2.Identity + rl * d1rpi) * tpl;
            }
            r = ri + tpi * rl * d1ti;
            t = tl * d1ti;
        }
        return r.IsFinite && t.IsFinite;
    }

    /// <summary>e^(i·q·x) for a wave whose q has Im ≥ 0 (never grows).</summary>
    internal static Complex Phase(Complex q, double x)
    {
        double damp = Math.Exp(-Math.Max(0.0, q.Imaginary) * x);
        (double sin, double cos) = Math.SinCos(q.Real * x);
        return new Complex(damp * cos, damp * sin);
    }

    // ---------------------------------------------------------------- coherency and Mueller matrices

    /// <summary>Adds weight·(J ⊗ J*) to <paramref name="f"/> (4×4, row-major; row index 2a + c and column 2b + d for
    /// J[a, b]·J*[c, d]).</summary>
    internal static void AddCoherency(Complex[] f, in J2 j, double weight)
    {
        Span<Complex> e = stackalloc Complex[4] { j.A, j.B, j.C, j.D };
        for (int a = 0; a < 2; a++)
            for (int c = 0; c < 2; c++)
                for (int b = 0; b < 2; b++)
                    for (int d = 0; d < 2; d++)
                        f[(2 * a + c) * 4 + 2 * b + d] += weight * e[2 * a + b] * Complex.Conjugate(e[2 * c + d]);
    }

    /// <summary>x ⊗ y* into <paramref name="k"/> (same layout as <see cref="AddCoherency"/>).</summary>
    private static void Kron(Complex[] k, in J2 x, in J2 y)
    {
        Span<Complex> ex = stackalloc Complex[4] { x.A, x.B, x.C, x.D };
        Span<Complex> ey = stackalloc Complex[4] { y.A, y.B, y.C, y.D };
        for (int a = 0; a < 2; a++)
            for (int c = 0; c < 2; c++)
                for (int b = 0; b < 2; b++)
                    for (int d = 0; d < 2; d++)
                        k[(2 * a + c) * 4 + 2 * b + d] = ex[2 * a + b] * Complex.Conjugate(ey[2 * c + d]);
    }

    /// <summary>
    /// The light of a thick plate, as coherency Σ J ⊗ J* added to <paramref name="f"/> with <paramref name="weight"/>:
    /// the beams that have crossed the substrate (thicker than the light's coherence length) add as intensities,
    /// while inside one beam the two substrate waves keep their phase relation.
    /// <list type="bullet">
    /// <item>Reflection: the front reflection, plus <paramref name="collected"/> × the beams that return after
    /// 1, 2, … reflections off the back: tp_f·W·(rp_f·W)^k·t_f with W = P_up·r_b·P_down.</item>
    /// <item>Transmission: the direct beam t_b·P_down·t_f, plus <paramref name="collected"/> × the beams after
    /// 1, 2, … round trips: t_b·P_down·(rp_f·W)^k·t_f.</item>
    /// </list>
    /// The series over k is summed in closed form in coherency space, (1 − L ⊗ L*)⁻¹ with L = rp_f·W.
    /// <paramref name="pd"/> and <paramref name="pu"/> are the substrate's propagation factors for its two down and two
    /// up waves. With <paramref name="collected"/> = 0 only the front reflection (or the direct beam) is added.
    /// </summary>
    internal static void AddPlate(Complex[] f, double weight, bool transmission, double collected,
        in J2 rf, in J2 tf, in J2 tpf, in J2 rpf, in J2 rb, in J2 tb,
        Complex pd0, Complex pd1, Complex pu0, Complex pu1, Scratch w)
    {
        if (transmission)
        {
            J2 direct = tb.ScaleColumns(pd0, pd1) * tf;
            if (!(collected > 0)) { AddCoherency(f, direct, weight); return; }
            AddCoherency(f, direct, weight * (1 - collected));
        }
        else
        {
            AddCoherency(f, rf, weight);
            if (!(collected > 0)) return;
        }

        J2 wRound = rb.ScaleRows(pu0, pu1).ScaleColumns(pd0, pd1);   // down at the top of the substrate → up at its top
        J2 loop = rpf * wRound;
        J2 outer = transmission ? tb.ScaleColumns(pd0, pd1) : tpf * wRound;

        // g = (1 − loop ⊗ loop*)⁻¹·(tf ⊗ tf*), then f += weight·collected·(outer ⊗ outer*)·g
        var a = w.K1;
        var g = w.K2;
        var o = w.K3;
        Kron(a, loop, loop);
        for (int i = 0; i < 16; i++) a[i] = -a[i];
        for (int i = 0; i < 4; i++) a[i * 4 + i] += Complex.One;
        Kron(g, tf, tf);
        if (!Solve4(a, g, 4)) return;
        Kron(o, outer, outer);
        double wc = weight * collected;
        for (int i = 0; i < 4; i++)
            for (int j = 0; j < 4; j++)
            {
                Complex s = Complex.Zero;
                for (int k = 0; k < 4; k++) s += o[i * 4 + k] * g[k * 4 + j];
                f[i * 4 + j] += wc * s;
            }
    }

    /// <summary>
    /// The Mueller matrix (4×4, row-major, not normalized) of the coherency <paramref name="f"/> accumulated by this
    /// class: M = A·F·A⁻¹ in the (p, s) basis, with the complex conjugate taken first so the result is in the app's
    /// N = n − ik convention. An isotropic sample gives m11·[[1, −N, 0, 0], [−N, 1, 0, 0], [0, 0, C, S], [0, 0, −S, C]].
    /// </summary>
    internal static void ToMueller(Complex[] f, double[] mueller)
    {
        // reorder (s, p) → (p, s) and conjugate: index 2a + c with a, c ∈ {s = 0, p = 1} becomes 3 − (2a + c)
        Span<Complex> g = stackalloc Complex[16];
        for (int i = 0; i < 4; i++)
            for (int j = 0; j < 4; j++)
                g[(3 - i) * 4 + (3 - j)] = Complex.Conjugate(f[i * 4 + j]);

        // A = [[1,0,0,1],[1,0,0,−1],[0,1,1,0],[0,i,−i,0]], A⁻¹ = ½·[[1,1,0,0],[0,0,1,−i],[0,0,1,i],[1,−1,0,0]]
        Span<Complex> ag = stackalloc Complex[16];
        Complex i1 = Complex.ImaginaryOne;
        for (int j = 0; j < 4; j++)
        {
            ag[0 * 4 + j] = g[0 * 4 + j] + g[3 * 4 + j];
            ag[1 * 4 + j] = g[0 * 4 + j] - g[3 * 4 + j];
            ag[2 * 4 + j] = g[1 * 4 + j] + g[2 * 4 + j];
            ag[3 * 4 + j] = i1 * (g[1 * 4 + j] - g[2 * 4 + j]);
        }
        for (int r = 0; r < 4; r++)
        {
            Complex c0 = ag[r * 4 + 0], c1 = ag[r * 4 + 1], c2 = ag[r * 4 + 2], c3 = ag[r * 4 + 3];
            mueller[r * 4 + 0] = 0.5 * (c0 + c3).Real;
            mueller[r * 4 + 1] = 0.5 * (c0 - c3).Real;
            mueller[r * 4 + 2] = 0.5 * (c1 + c2).Real;
            mueller[r * 4 + 3] = 0.5 * (i1 * (c2 - c1)).Real;
        }
    }
}
