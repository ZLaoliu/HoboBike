using System;

namespace HoboBike.Core
{
    public enum DialClickTone : byte
    {
        None = 0,
        SoftTick = 1,
        DampedDrag = 2,
        CrispDoubleClick = 3,
        RingLocked = 4,
        JamReset = 5,
        UnlockedAll = 6,
        PairReadyDoubleSnap = 7,
        DecoyShallowBounce = 8,
        PairLocked = 9
    }

    public readonly struct DialStepFeedback
    {
        public int ActiveRing { get; init; }
        public int TickPosition { get; init; }
        public float ProbeDrop { get; init; }
        public bool IsOnTargetNotch { get; init; }
        public bool IsDecoyNotch { get; init; }
        public bool AllRingsAligned { get; init; }
        public float VisualTremble { get; init; }
        public DialClickTone Tone { get; init; }
        public int MovedRingMask { get; init; }
    }

    /// <summary>
    /// Brain-teaser mechanical Combination Dial Lock (always 4 rings, ALL 4 probes must seat simultaneously!).
    /// Supports ALL 4 difficulty stars (1★..4★) using randomly permuted unimodular gear matrices over Z_24
    /// (|det(M)| == 1 -> mathematically 100% solvable from ANY state via multiple strategies, zero dead-ends!):
    /// - 1★: 4 independent rings (pure tactile probe reading, zero decoys).
    /// - 2★: Randomly paired 2+2 coupled rings (NOT fixed 1-2/3-4!) with varied unimodular gear ratios
    ///       (1:1 & 1:2, 1:-1 & 1:0, 1:2 & 1:3, 1:-2 & 1:-1) + 1 shallow decoy groove per ring.
    /// - 3★: Random 3-ring coupled triad (cascading 3-way spin / counter-spin / planetary 1:2:3) + 4th ring
    ///       (solo or softly linked) + 1~2 shallow decoy grooves per ring.
    /// - 4★: Full 4-ring cross-coupled gear train (every ring drives 2~3 rings with mixed 1:1, 1:-1, 1:2, 1:3 ratios,
    ///       strictly |det| = 1) + 2 shallow decoy grooves per ring.
    /// Players deduce the coupling organically by watching which rings rotate when turning each ring!
    /// </summary>
    public sealed class DialLockEngine
    {
        public const int TicksPerRing = 24;
        public const int FixedRingCount = 4;

        private readonly int[] _positions = new int[FixedRingCount];
        private readonly int[] _targets = new int[FixedRingCount];
        private readonly int[] _decoyA = new int[FixedRingCount];
        private readonly int[] _decoyB = new int[FixedRingCount];
        // _moveMatrix[controlRing, affectedRing] = delta ticks per +1 turn of controlRing
        private readonly int[,] _moveMatrix = new int[FixedRingCount, FixedRingCount];
        private readonly int[] _lastDeltas = new int[FixedRingCount];
        private readonly Random _rng;

        public int RingCount => FixedRingCount;
        public int LockStars { get; }
        public bool HasCoupling => LockStars >= 2;
        public int ActiveRingIndex { get; private set; }
        public float JamCooldownRemaining { get; private set; }
        public bool IsUnlocked { get; private set; }
        public float SkillClarityFactor { get; }
        public int MistakeCount { get; private set; }
        public float ElapsedSeconds { get; private set; }
        public float CurrentTrembleIntensity { get; private set; }

        public DialLockEngine(int lockStars, int seed, int lockpickingSkillLevel = 0, int stealingSkillLevel = 0)
        {
            LockStars = Math.Clamp(lockStars, 1, 4);
            _rng = new Random(seed ^ 0x51A7E21);

            int combinedSkill = Math.Clamp(lockpickingSkillLevel, 0, 10) + Math.Clamp(stealingSkillLevel, 0, 10);
            SkillClarityFactor = 1.0f + combinedSkill * 0.030f;

            // 1. Build randomly permuted unimodular coupling matrix (strictly |det| == 1 => ALWAYS solvable!)
            BuildCouplingMatrix(LockStars);

            // 2. Roll target ticks and shallow decoy grooves per ring
            for (int i = 0; i < FixedRingCount; i++)
            {
                _targets[i] = _rng.Next(TicksPerRing);
                _positions[i] = _targets[i];
                _decoyA[i] = -1;
                _decoyB[i] = -1;

                if (LockStars == 2)
                {
                    _decoyA[i] = WrapTick(_targets[i] + _rng.Next(6, 18));
                }
                else if (LockStars == 3)
                {
                    _decoyA[i] = WrapTick(_targets[i] + _rng.Next(5, 11));
                    if (_rng.Next(2) == 0)
                        _decoyB[i] = WrapTick(_targets[i] + _rng.Next(14, 20));
                }
                else if (LockStars >= 4)
                {
                    _decoyA[i] = WrapTick(_targets[i] + _rng.Next(6, 18));
                }
            }

            // 3. Scramble backwards from solved target via legal moves so puzzle is lively & guaranteed reachable!
            int scrambleMoves = LockStars switch
            {
                1 => 12,
                2 => 14,
                3 => 16,
                _ => 18
            };
            for (int attempt = 0; attempt < 6; attempt++)
            {
                for (int i = 0; i < FixedRingCount; i++)
                    _positions[i] = _targets[i];

                for (int s = 0; s < scrambleMoves; s++)
                {
                    int r = _rng.Next(FixedRingCount);
                    int dir = _rng.Next(2) == 0 ? 1 : -1;
                    int steps = _rng.Next(1, 5);
                    for (int c = 0; c < FixedRingCount; c++)
                        _positions[c] = WrapTick(_positions[c] + _moveMatrix[r, c] * dir * steps);
                }

                // Ensure at least 3 of 4 rings start genuinely displaced from their true target
                int displaced = 0;
                for (int i = 0; i < FixedRingCount; i++)
                    if (CircularDistance(_positions[i], _targets[i]) >= 3) displaced++;
                if (displaced >= 3)
                    break;
            }
        }

        private void BuildCouplingMatrix(int stars)
        {
            // Random permutation p[0..3] of the 4 physical rings so connections are NEVER fixed to (1,2) & (3,4)!
            int[] p = { 0, 1, 2, 3 };
            for (int i = 3; i > 0; i--)
            {
                int j = _rng.Next(i + 1);
                (p[i], p[j]) = (p[j], p[i]);
            }

            // Build canonical unimodular matrix C (4x4, |det(C)| == 1) in permuted basis, then map onto physical rings!
            int[,] c = new int[4, 4];

            if (stars == 1)
            {
                // Independent 4 rings: identity matrix
                for (int i = 0; i < 4; i++) c[i, i] = 1;
            }
            else if (stars == 2)
            {
                // Two random coupled pairs (p[0],p[1]) and (p[2],p[3]) with varied invertible ratios!
                FillPairBlock(c, 0, _rng.Next(5));
                FillPairBlock(c, 2, _rng.Next(5));
            }
            else if (stars == 3)
            {
                // Random 3-ring coupled triad on {p[0], p[1], p[2]} + 4th ring p[3] (solo or softly dragged!)
                int variant = _rng.Next(3);
                if (variant == 0)
                {
                    // 3-way cascade: p0 turns all 3 (1:1:1), p1 shifts (0:1:2), p2 shifts (0:0:1) or (1:1:2)
                    c[0, 0] = 1; c[0, 1] = 1; c[0, 2] = 1;
                    c[1, 1] = 1; c[1, 2] = 2;
                    c[2, 2] = 1;
                }
                else if (variant == 1)
                {
                    // Counter-spinning triad: p0 turns (1:-1:1), p1 turns (0:1:-1), p2 turns (0:0:1)
                    c[0, 0] = 1; c[0, 1] = -1; c[0, 2] = 1;
                    c[1, 1] = 1; c[1, 2] = -1;
                    c[2, 2] = 1;
                }
                else
                {
                    // 1:2 / 1:3 planetary triad: p0 -> (1:2:1), p1 -> (0:1:1), p2 -> (0:1:2), det = 1*(2-1) = +1
                    c[0, 0] = 1; c[0, 1] = 2; c[0, 2] = 1;
                    c[1, 1] = 1; c[1, 2] = 1;
                    c[2, 1] = 1; c[2, 2] = 2;
                }

                // 4th ring p[3]: either softly dragged by p[0] (50%) or independent (50%), always |det|=1!
                if (_rng.Next(2) == 0)
                    c[0, 3] = _rng.Next(2) == 0 ? 1 : -1;
                c[3, 3] = 1;
            }
            else
            {
                // 4★: Full 4-ring cross-coupled gear train (every ring drives 2~3 rings, rich 1:2 / 1:3 / -1 ratios, strictly |det|=1!)
                int variant = _rng.Next(3);
                if (variant == 0)
                {
                    // Overlapping 3-ring + 2-ring differential chain (det = +1)
                    c[0, 0] = 1; c[0, 1] = 1; c[0, 2] = 1; c[0, 3] = 0;
                    c[1, 0] = 0; c[1, 1] = 1; c[1, 2] = 2; c[1, 3] = 1;
                    c[2, 0] = 0; c[2, 1] = 0; c[2, 2] = 1; c[2, 3] = 1;
                    c[3, 0] = 0; c[3, 1] = 0; c[3, 2] = 1; c[3, 3] = 2;
                }
                else if (variant == 1)
                {
                    // Counter-gear bridge with 1:2 & 1:3 ratios (det = 1*(3-2) = +1)
                    c[0, 0] = 1; c[0, 1] = -1; c[0, 2] = 1; c[0, 3] = 0;
                    c[1, 0] = 0; c[1, 1] = 1;  c[1, 2] = 2; c[1, 3] = -1;
                    c[2, 0] = 0; c[2, 1] = 0;  c[2, 2] = 1; c[2, 3] = 2;
                    c[3, 0] = 0; c[3, 1] = 0;  c[3, 2] = 1; c[3, 3] = 3;
                }
                else
                {
                    // Dual-triad reverse interlock (det = 1*(-1 - (-2)) = +1)
                    c[0, 0] = 1; c[0, 1] = 2; c[0, 2] = 0;  c[0, 3] = 1;
                    c[1, 0] = 0; c[1, 1] = 1; c[1, 2] = -1; c[1, 3] = 1;
                    c[2, 0] = 0; c[2, 1] = 0; c[2, 2] = 1;  c[2, 3] = -2;
                    c[3, 0] = 0; c[3, 1] = 0; c[3, 2] = 1;  c[3, 3] = -1;
                }
            }

            // Conjugate into physical ring indices: turning physical ring p[row] shifts physical ring p[col] by c[row, col]
            for (int r = 0; r < 4; r++)
                for (int col = 0; col < 4; col++)
                    _moveMatrix[p[r], p[col]] = c[r, col];
        }

        private static void FillPairBlock(int[,] c, int offset, int variant)
        {
            switch (variant)
            {
                case 0: // 1:1 co-rotate & 1:2 differential (det = +1)
                    c[offset, offset] = 1; c[offset, offset + 1] = 1;
                    c[offset + 1, offset] = 1; c[offset + 1, offset + 1] = 2;
                    break;
                case 1: // 1:-1 counter-rotate & 1:0 solo (det = +1)
                    c[offset, offset] = 1; c[offset, offset + 1] = -1;
                    c[offset + 1, offset] = 0; c[offset + 1, offset + 1] = 1;
                    break;
                case 2: // 1:2 & 1:3 differential (det = 3 - 2 = +1)
                    c[offset, offset] = 1; c[offset, offset + 1] = 2;
                    c[offset + 1, offset] = 1; c[offset + 1, offset + 1] = 3;
                    break;
                case 3: // 1:-2 & 1:-1 reverse differential (det = -1 - (-2) = +1)
                    c[offset, offset] = 1; c[offset, offset + 1] = -2;
                    c[offset + 1, offset] = 1; c[offset + 1, offset + 1] = -1;
                    break;
                default: // 2:1 & 1:1 symmetric differential (det = +1)
                    c[offset, offset] = 2; c[offset, offset + 1] = 1;
                    c[offset + 1, offset] = 1; c[offset + 1, offset + 1] = 1;
                    break;
            }
        }

        public int GetRingPosition(int ring) => _positions[ring];
        public int GetRingTargetForDebug(int ring) => _targets[ring];
        public int GetCouplingDelta(int controlRing, int affectedRing) => _moveMatrix[controlRing, affectedRing];
        public int GetLastMovedDelta(int ring) => _lastDeltas[ring];

        public bool IsAtDecoy(int ring)
        {
            if (LockStars < 2) return false;
            return _positions[ring] == _decoyA[ring] || _positions[ring] == _decoyB[ring];
        }

        public bool IsAtNotch(int ring) => CircularDistance(_positions[ring], _targets[ring]) == 0;

        public bool AreAllFourAligned()
        {
            for (int i = 0; i < FixedRingCount; i++)
                if (!IsAtNotch(i)) return false;
            return true;
        }

        public int AlignedRingCount
        {
            get
            {
                int count = 0;
                for (int i = 0; i < FixedRingCount; i++)
                    if (IsAtNotch(i)) count++;
                return count;
            }
        }

        /// <summary>
        /// Mechanical side-probe horizontal slide depth [0..1]:
        /// - 1.00: True notch (probe slides deep into the lock body!)
        /// - 0.36: Shallow decoy groove (clearly shallow + jitter!)
        /// - 0.18..0.48: Immediate ±1..2 neighbors (gentle ramp)
        /// - 0.00: Smooth steel face
        /// </summary>
        public float GetProbeDrop(int ring)
        {
            if (IsUnlocked) return 1.0f;
            int dist = CircularDistance(_positions[ring], _targets[ring]);
            if (dist == 0) return 1.0f;
            if (IsAtDecoy(ring)) return 0.36f;
            if (dist == 1) return Math.Clamp(0.42f * SkillClarityFactor, 0.38f, 0.56f);
            if (dist == 2) return 0.16f;
            return 0f;
        }

        public void Tick(float dt)
        {
            if (dt <= 0f || IsUnlocked)
                return;

            ElapsedSeconds += dt;
            if (JamCooldownRemaining > 0f)
                JamCooldownRemaining = MathF.Max(0f, JamCooldownRemaining - dt);

            if (CurrentTrembleIntensity > 0f)
                CurrentTrembleIntensity = MathF.Max(0f, CurrentTrembleIntensity - dt * 3.0f);
        }

        public void SelectRing(int index)
        {
            if (IsUnlocked || JamCooldownRemaining > 0f)
                return;
            ActiveRingIndex = ((index % FixedRingCount) + FixedRingCount) % FixedRingCount;
        }

        public void StepRingSelection(int delta) => SelectRing(ActiveRingIndex + delta);

        public DialStepFeedback RotateActiveRing(int deltaTicks)
        {
            Array.Clear(_lastDeltas, 0, FixedRingCount);

            if (IsUnlocked || JamCooldownRemaining > 0f || deltaTicks == 0)
            {
                return new DialStepFeedback
                {
                    ActiveRing = ActiveRingIndex,
                    TickPosition = _positions[ActiveRingIndex],
                    ProbeDrop = GetProbeDrop(ActiveRingIndex),
                    IsOnTargetNotch = IsAtNotch(ActiveRingIndex),
                    AllRingsAligned = AreAllFourAligned(),
                    VisualTremble = CurrentTrembleIntensity,
                    Tone = DialClickTone.None
                };
            }

            int step = Math.Sign(deltaTicks);
            int movedMask = 0;
            bool anyNewlySeated = false;
            bool anyMovedDecoy = false;
            int bestDist = 99;

            for (int i = 0; i < FixedRingCount; i++)
            {
                int d = _moveMatrix[ActiveRingIndex, i] * step;
                _lastDeltas[i] = d;
                if (d != 0)
                {
                    movedMask |= (1 << i);
                    _positions[i] = WrapTick(_positions[i] + d);
                    if (IsAtNotch(i)) anyNewlySeated = true;
                    if (IsAtDecoy(i)) anyMovedDecoy = true;
                    bestDist = Math.Min(bestDist, CircularDistance(_positions[i], _targets[i]));
                }
            }

            bool allAligned = AreAllFourAligned();
            DialClickTone tone;
            float tremble;

            if (allAligned)
            {
                tone = DialClickTone.PairReadyDoubleSnap;
                tremble = 1.0f;
            }
            else if (anyNewlySeated)
            {
                tone = DialClickTone.CrispDoubleClick;
                tremble = 0.80f;
            }
            else if (anyMovedDecoy)
            {
                tone = DialClickTone.DecoyShallowBounce;
                tremble = 0.34f;
            }
            else if (bestDist <= 2)
            {
                tone = DialClickTone.DampedDrag;
                tremble = bestDist == 1 ? 0.40f : 0.20f;
            }
            else
            {
                tone = DialClickTone.SoftTick;
                tremble = 0.05f;
            }

            CurrentTrembleIntensity = tremble;

            return new DialStepFeedback
            {
                ActiveRing = ActiveRingIndex,
                TickPosition = _positions[ActiveRingIndex],
                ProbeDrop = GetProbeDrop(ActiveRingIndex),
                IsOnTargetNotch = IsAtNotch(ActiveRingIndex),
                IsDecoyNotch = IsAtDecoy(ActiveRingIndex),
                AllRingsAligned = allAligned,
                VisualTremble = tremble,
                Tone = tone,
                MovedRingMask = movedMask
            };
        }

        /// <summary>
        /// Attempts to pop the padlock shackle: succeeds ONLY when ALL 4 mechanical probes are seated simultaneously!
        /// Premature attempts rattle the shackle briefly WITHOUT scrambling away the player's deduced alignment.
        /// </summary>
        public DialClickTone TryEngageActiveRing()
        {
            if (IsUnlocked || JamCooldownRemaining > 0f)
                return DialClickTone.None;

            if (AreAllFourAligned())
            {
                IsUnlocked = true;
                return DialClickTone.UnlockedAll;
            }

            MistakeCount++;
            JamCooldownRemaining = 0.52f;
            CurrentTrembleIntensity = 1.0f;
            return DialClickTone.JamReset;
        }

        /// <summary>
        /// Exact integer determinant of the 4x4 coupling matrix (used by unit tests to prove |det| == 1 / invertibility mod 24!).
        /// </summary>
        public int ComputeCouplingDeterminant()
        {
            double[,] a = new double[4, 4];
            for (int r = 0; r < 4; r++)
                for (int col = 0; col < 4; col++)
                    a[r, col] = _moveMatrix[r, col];

            double det = 1.0;
            for (int i = 0; i < 4; i++)
            {
                int pivot = i;
                for (int r = i + 1; r < 4; r++)
                    if (Math.Abs(a[r, i]) > Math.Abs(a[pivot, i])) pivot = r;
                if (Math.Abs(a[pivot, i]) < 1e-9) return 0;
                if (pivot != i)
                {
                    det = -det;
                    for (int col = i; col < 4; col++)
                        (a[i, col], a[pivot, col]) = (a[pivot, col], a[i, col]);
                }
                det *= a[i, i];
                for (int r = i + 1; r < 4; r++)
                {
                    double f = a[r, i] / a[i, i];
                    for (int col = i; col < 4; col++)
                        a[r, col] -= f * a[i, col];
                }
            }
            return (int)Math.Round(det);
        }

        /// <summary>
        /// Computes exact number of turns per ring mod 24 to solve the current state (proof of solvability!).
        /// </summary>
        public int[] ComputeExactSolutionMod24()
        {
            // Solve x * M ≡ (target - pos) (mod 24) via Gaussian elimination over Z_24 (guaranteed unique since |det(M)| == 1!)
            int[,] aug = new int[4, 5];
            for (int col = 0; col < 4; col++)
            {
                for (int row = 0; row < 4; row++)
                    aug[col, row] = WrapTick(_moveMatrix[row, col]);
                aug[col, 4] = WrapTick(_targets[col] - _positions[col]);
            }

            for (int p = 0; p < 4; p++)
            {
                int piv = -1;
                for (int r = p; r < 4; r++)
                {
                    if (ModInverse24(aug[r, p]) > 0) { piv = r; break; }
                }
                if (piv < 0) return Array.Empty<int>();
                if (piv != p)
                {
                    for (int k = p; k < 5; k++)
                        (aug[p, k], aug[piv, k]) = (aug[piv, k], aug[p, k]);
                }
                int inv = ModInverse24(aug[p, p]);
                for (int k = p; k < 5; k++)
                    aug[p, k] = WrapTick(aug[p, k] * inv);

                for (int r = 0; r < 4; r++)
                {
                    if (r == p) continue;
                    int f = aug[r, p];
                    if (f == 0) continue;
                    for (int k = p; k < 5; k++)
                        aug[r, k] = WrapTick(aug[r, k] - f * aug[p, k]);
                }
            }

            return new[] { aug[0, 4], aug[1, 4], aug[2, 4], aug[3, 4] };
        }

        private static int ModInverse24(int a)
        {
            int v = WrapTick(a);
            for (int x = 1; x < 24; x++)
                if ((v * x) % 24 == 1) return x;
            return 0;
        }

        public static int WrapTick(int t) => ((t % TicksPerRing) + TicksPerRing) % TicksPerRing;

        public static int CircularDistance(int a, int b)
        {
            int diff = Math.Abs(WrapTick(a) - WrapTick(b));
            return Math.Min(diff, TicksPerRing - diff);
        }
    }
}
