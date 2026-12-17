using System;
using UnityEngine;

namespace AutomaticTextureReplacer
{
    [Serializable]
    public sealed class FountainJetConfiguration
    {
        public float PositionX;
        public float PositionY = 0.5f;
        public float PositionZ;
        public float RotationX;
        public float RotationY;
        public float RotationZ;
        public float InitialSpeed = 13f;
        public float InitialSpeedSpread = 0.3f;
        public float JetConeWidth = 2.5f;
        public int DetailDistanceSlider = 3;
        public float ParticleSize = 0.9f;
        public float MaxAngularSpeed = 720f;
        public float Density = 1.2f;
        public float DropletOpacity = 0.5f;
        public bool DropletRefractionAlphaMask;
        public float DropletRefractionStrength = 3f;
        public float SplashOpacity = 0.4f;
        public float FoamOpacity = 0.05f;
        public int DropletCount = 5;
        public float MomentumRetentionCoefficient = 0.2f;
        public float JetConeMinAngle;
        public float SplashConeWidth = 70f;
        public float SplashSizeMultiplier = 0.5f;

        public static FountainJetConfiguration CreateDefault() => new FountainJetConfiguration();
        public FountainJetConfiguration Copy() => (FountainJetConfiguration)MemberwiseClone();

        public void Clamp()
        {
            PositionX = Mathf.Clamp(PositionX, -10f, 10f);
            PositionY = Mathf.Clamp(PositionY, -2f, 20f);
            PositionZ = Mathf.Clamp(PositionZ, -10f, 10f);
            RotationX = Mathf.Clamp(RotationX, -180f, 180f);
            RotationY = Mathf.Clamp(RotationY, -180f, 180f);
            RotationZ = Mathf.Clamp(RotationZ, -180f, 180f);
            InitialSpeed = Mathf.Clamp(InitialSpeed, 0f, 50f);
            InitialSpeedSpread = Mathf.Clamp01(InitialSpeedSpread);
            JetConeWidth = Mathf.Clamp(JetConeWidth, 0f, 90f);
            DetailDistanceSlider = Mathf.Clamp(DetailDistanceSlider, 1, 3);
            ParticleSize = Mathf.Clamp(ParticleSize, 0.1f, 5f);
            MaxAngularSpeed = Mathf.Clamp(MaxAngularSpeed, 0f, 1440f);
            Density = Mathf.Clamp(Density, 0f, 10f);
            DropletOpacity = Mathf.Clamp01(DropletOpacity);
            DropletRefractionStrength = Mathf.Clamp(DropletRefractionStrength, 0f, 20f);
            SplashOpacity = Mathf.Clamp01(SplashOpacity);
            FoamOpacity = Mathf.Clamp01(FoamOpacity);
            DropletCount = Mathf.Clamp(DropletCount, 0, 100);
            MomentumRetentionCoefficient = Mathf.Clamp01(MomentumRetentionCoefficient);
            JetConeMinAngle = Mathf.Clamp(JetConeMinAngle, 0f, 90f);
            SplashConeWidth = Mathf.Clamp(SplashConeWidth, 0f, 90f);
            SplashSizeMultiplier = Mathf.Clamp(SplashSizeMultiplier, 0f, 1f);
        }
    }
}
