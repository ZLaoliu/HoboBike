using System;
using UnityEngine;

namespace HoboBike.GameBridge
{
    /// <summary>
    /// Synthesizes crisp, lightweight procedural AudioClips at runtime so the mod needs zero external asset bundles:
    /// bicycle bell, dial ratchet ticks, exact-notch double-click, pin shear-line snap, spool clunk,
    /// bobbypin break snap, police whistle, brake hiss, and metallic crash.
    /// </summary>
    public sealed class BikeAudioSynth
    {
        private const int SampleRate = 22050;

        private GameObject? _hostGo;
        private AudioSource? _source;

        private AudioClip? _bellClip;
        private AudioClip? _dialTickClip;
        private AudioClip? _dialDampedClip;
        private AudioClip? _dialDoubleClickClip;
        private AudioClip? _dialJamClip;
        private AudioClip? _pinBindClickClip;
        private AudioClip? _pinFalseClickClip;
        private AudioClip? _pinSpoolClip;
        private AudioClip? _pickCreakClip;
        private AudioClip? _oversetCrunchClip;
        private AudioClip? _pinDropRattleClip;
        private AudioClip? _pickBreakClip;
        private AudioClip? _unlockSuccessClip;
        private AudioClip? _policeWhistleClip;
        private AudioClip? _crashClip;
        private AudioClip? _brakeClip;
        private AudioClip? _landingThudClip;

        public void EnsureInitialized()
        {
            if (_source != null)
                return;

            try
            {
                _hostGo = new GameObject("HoboBike_AudioSynth");
                UnityEngine.Object.DontDestroyOnLoad(_hostGo);
                _source = _hostGo.AddComponent<AudioSource>();
                _source.spatialBlend = 0f;
                _source.playOnAwake = false;

                _bellClip = BuildBellClip();
                _dialTickClip = BuildPulseClip("DialTick", 0.032f, 1650f, 3400f, 0.45f);
                _dialDampedClip = BuildPulseClip("DialDamped", 0.048f, 620f, 1280f, 0.58f);
                _dialDoubleClickClip = BuildDoubleClickClip();
                _dialJamClip = BuildNoiseBurstClip("DialJam", 0.16f, 220f, 0.55f);
                _pinBindClickClip = BuildPulseClip("PinBind", 0.055f, 2100f, 4200f, 0.72f);
                _pinFalseClickClip = BuildPulseClip("PinFalse", 0.040f, 1180f, 1950f, 0.38f);
                _pinSpoolClip = BuildPulseClip("PinSpool", 0.075f, 440f, 890f, 0.62f);
                _pickCreakClip = BuildPickCreakClip();
                _oversetCrunchClip = BuildNoiseBurstClip("OversetCrunch", 0.19f, 190f, 0.85f);
                _pinDropRattleClip = BuildPinRattleClip();
                _pickBreakClip = BuildPickBreakClip();
                _unlockSuccessClip = BuildUnlockSuccessClip();
                _policeWhistleClip = BuildPoliceWhistleClip();
                _crashClip = BuildNoiseBurstClip("BikeCrash", 0.34f, 130f, 0.90f);
                _brakeClip = BuildNoiseBurstClip("BikeBrake", 0.18f, 1800f, 0.28f);
                _landingThudClip = BuildPulseClip("BikeLanding", 0.14f, 92f, 165f, 0.72f);
            }
            catch (Exception ex)
            {
                BikePlugin.LogSource.LogWarning($"[AudioSynth] Init skipped: {ex.Message}");
            }
        }

        public void PlayBell() => Play(_bellClip, 0.95f);
        public void PlayDialTick() => Play(_dialTickClip, 0.55f);
        public void PlayDialDamped() => Play(_dialDampedClip, 0.75f);
        public void PlayDialDoubleClick() => Play(_dialDoubleClickClip, 0.95f);
        public void PlayDialJam() => Play(_dialJamClip, 0.70f);
        public void PlayPinSetClick() => Play(_pinBindClickClip, 0.88f);
        public void PlayPinFalseClick() => Play(_pinFalseClickClip, 0.52f);
        public void PlayPinSpoolFeedback() => Play(_pinSpoolClip, 0.78f);
        public void PlayPickStrainCreak(float stress01) => Play(_pickCreakClip, Mathf.Lerp(0.32f, 0.95f, Mathf.Clamp01(stress01)));
        public void PlayOversetCrunch() => Play(_oversetCrunchClip, 0.92f);
        public void PlayPinDropRattle() => Play(_pinDropRattleClip, 0.72f);
        public void PlayPickBreakSnap() => Play(_pickBreakClip, 1.0f);
        public void PlayUnlockSuccess() => Play(_unlockSuccessClip, 0.95f);
        public void PlayPoliceWhistle() => Play(_policeWhistleClip, 0.92f);
        public void PlayCrash() => Play(_crashClip, 0.95f);
        public void PlayBrake() => Play(_brakeClip, 0.45f);
        public void PlayLandingThud(float intensity01) => Play(_landingThudClip, Mathf.Lerp(0.32f, 0.92f, Mathf.Clamp01(intensity01)));

        private void Play(AudioClip? clip, float gain)
        {
            if (clip == null || _source == null)
                return;
            float vol = Mathf.Clamp01(BikePlugin.Settings.SoundVolume.Value * gain);
            if (vol <= 0.005f)
                return;
            try { _source.PlayOneShot(clip, vol); } catch { }
        }

        private static AudioClip CreateClip(string name, float[] samples)
        {
            var clip = AudioClip.Create(name, samples.Length, 1, SampleRate, false);
            clip.SetData(samples, 0);
            return clip;
        }

        private static AudioClip BuildBellClip()
        {
            int len = (int)(SampleRate * 0.58f);
            var data = new float[len];
            for (int i = 0; i < len; i++)
            {
                float t = (float)i / SampleRate;
                // Two quick strikes ("ding-ding!") at t=0 and t=0.14s
                float s1 = RingAt(t, 0.0f);
                float s2 = RingAt(t, 0.14f);
                data[i] = Mathf.Clamp((s1 + s2) * 0.55f, -1f, 1f);
            }
            return CreateClip("BikeBell", data);

            static float RingAt(float t, float offset)
            {
                float dt = t - offset;
                if (dt < 0f) return 0f;
                float env = Mathf.Exp(-dt * 8.5f);
                return env * (0.65f * Mathf.Sin(2f * Mathf.PI * 2460f * dt) +
                              0.25f * Mathf.Sin(2f * Mathf.PI * 4920f * dt) +
                              0.10f * Mathf.Sin(2f * Mathf.PI * 3690f * dt));
            }
        }

        private static AudioClip BuildPulseClip(string name, float dur, float f1, float f2, float amp)
        {
            int len = Math.Max(32, (int)(SampleRate * dur));
            var data = new float[len];
            for (int i = 0; i < len; i++)
            {
                float t = (float)i / SampleRate;
                float env = Mathf.Exp(-t * (8f / dur));
                float s = 0.6f * Mathf.Sin(2f * Mathf.PI * f1 * t) + 0.4f * Mathf.Sin(2f * Mathf.PI * f2 * t);
                data[i] = Mathf.Clamp(s * env * amp, -1f, 1f);
            }
            return CreateClip(name, data);
        }

        private static AudioClip BuildDoubleClickClip()
        {
            int len = (int)(SampleRate * 0.13f);
            var data = new float[len];
            for (int i = 0; i < len; i++)
            {
                float t = (float)i / SampleRate;
                float c1 = t < 0.045f ? Mathf.Exp(-t * 95f) * Mathf.Sin(2f * Mathf.PI * 2300f * t) : 0f;
                float dt2 = t - 0.055f;
                float c2 = dt2 >= 0f ? Mathf.Exp(-dt2 * 80f) * Mathf.Sin(2f * Mathf.PI * 3150f * dt2) : 0f;
                data[i] = Mathf.Clamp((c1 + c2 * 1.1f) * 0.72f, -1f, 1f);
            }
            return CreateClip("DialDoubleClick", data);
        }

        private static AudioClip BuildPickCreakClip()
        {
            int len = (int)(SampleRate * 0.052f);
            var data = new float[len];
            var rng = new System.Random(307);
            for (int i = 0; i < len; i++)
            {
                float t = (float)i / SampleRate;
                float env = Mathf.Exp(-t * 58f);
                float metallic = 0.55f * Mathf.Sin(2f * Mathf.PI * (2650f + 950f * t * 18f) * t) +
                                 0.35f * Mathf.Sin(2f * Mathf.PI * 4120f * t) +
                                 0.20f * ((float)rng.NextDouble() * 2f - 1f);
                data[i] = Mathf.Clamp(metallic * env * 0.78f, -1f, 1f);
            }
            return CreateClip("PickStrainCreak", data);
        }

        private static AudioClip BuildPinRattleClip()
        {
            int len = (int)(SampleRate * 0.14f);
            var data = new float[len];
            for (int i = 0; i < len; i++)
            {
                float t = (float)i / SampleRate;
                float p1 = t < 0.045f ? Mathf.Exp(-t * 90f) * Mathf.Sin(2f * Mathf.PI * 1450f * t) : 0f;
                float dt2 = t - 0.045f;
                float p2 = (dt2 >= 0f && dt2 < 0.045f) ? Mathf.Exp(-dt2 * 95f) * Mathf.Sin(2f * Mathf.PI * 1120f * dt2) * 0.75f : 0f;
                float dt3 = t - 0.09f;
                float p3 = dt3 >= 0f ? Mathf.Exp(-dt3 * 110f) * Mathf.Sin(2f * Mathf.PI * 980f * dt3) * 0.50f : 0f;
                data[i] = Mathf.Clamp((p1 + p2 + p3) * 0.72f, -1f, 1f);
            }
            return CreateClip("PinDropRattle", data);
        }

        private static AudioClip BuildPickBreakClip()
        {
            int len = (int)(SampleRate * 0.22f);
            var data = new float[len];
            var rng = new System.Random(101);
            for (int i = 0; i < len; i++)
            {
                float t = (float)i / SampleRate;
                float env = Mathf.Exp(-t * 28f);
                float snap = Mathf.Sin(2f * Mathf.PI * 3800f * t) * 0.55f +
                             ((float)rng.NextDouble() * 2f - 1f) * 0.55f;
                data[i] = Mathf.Clamp(snap * env * 0.95f, -1f, 1f);
            }
            return CreateClip("PickBreakSnap", data);
        }

        private static AudioClip BuildUnlockSuccessClip()
        {
            int len = (int)(SampleRate * 0.28f);
            var data = new float[len];
            for (int i = 0; i < len; i++)
            {
                float t = (float)i / SampleRate;
                float clack1 = Mathf.Exp(-t * 45f) * Mathf.Sin(2f * Mathf.PI * 920f * t);
                float dt2 = t - 0.075f;
                float clack2 = dt2 >= 0f ? Mathf.Exp(-dt2 * 22f) * (0.6f * Mathf.Sin(2f * Mathf.PI * 1420f * dt2) + 0.4f * Mathf.Sin(2f * Mathf.PI * 2130f * dt2)) : 0f;
                data[i] = Mathf.Clamp((clack1 + clack2) * 0.78f, -1f, 1f);
            }
            return CreateClip("UnlockSuccess", data);
        }

        private static AudioClip BuildPoliceWhistleClip()
        {
            int len = (int)(SampleRate * 0.65f);
            var data = new float[len];
            for (int i = 0; i < len; i++)
            {
                float t = (float)i / SampleRate;
                float env = t < 0.04f ? (t / 0.04f) : (t > 0.52f ? Mathf.Max(0f, (0.65f - t) / 0.13f) : 1f);
                // Pea-whistle trill modulation (~28 Hz FM/AM)
                float trill = 0.72f + 0.28f * Mathf.Sin(2f * Mathf.PI * 28f * t);
                float freq = 2780f + 120f * Mathf.Sin(2f * Mathf.PI * 28f * t);
                float s = Mathf.Sin(2f * Mathf.PI * freq * t) + 0.25f * Mathf.Sin(2f * Mathf.PI * (freq * 1.48f) * t);
                data[i] = Mathf.Clamp(s * env * trill * 0.52f, -1f, 1f);
            }
            return CreateClip("PoliceWhistle", data);
        }

        private static AudioClip BuildNoiseBurstClip(string name, float dur, float toneHz, float amp)
        {
            int len = Math.Max(64, (int)(SampleRate * dur));
            var data = new float[len];
            var rng = new System.Random(name.GetHashCode());
            for (int i = 0; i < len; i++)
            {
                float t = (float)i / SampleRate;
                float env = Mathf.Exp(-t * (5.5f / dur));
                float n = ((float)rng.NextDouble() * 2f - 1f) * 0.65f;
                float tone = Mathf.Sin(2f * Mathf.PI * toneHz * t) * 0.35f;
                data[i] = Mathf.Clamp((n + tone) * env * amp, -1f, 1f);
            }
            return CreateClip(name, data);
        }

        public void Dispose()
        {
            if (_hostGo != null)
            {
                UnityEngine.Object.Destroy(_hostGo);
                _hostGo = null;
                _source = null;
            }
        }
    }
}
