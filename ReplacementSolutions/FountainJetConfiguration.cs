using System;
using UnityEngine;

namespace AutomaticTextureReplacer
{
    [Serializable]
    public sealed class FountainJetConfiguration
    {
        public float PositionX;
        public float PositionY = 0.51f;
        public float PositionZ;
        public float RotationX;
        public float RotationY;
        public float RotationZ;
        public float InitialSpeed = 17.15f;
        public float ConeAngle = 2f;
        public float ParticleSize = 1f;
        public float MaxAngularSpeed = 360f;
        public float ParticlesPerSecond = 2880f;
        public float CutoffPlaneY = 0.8f;
        public float FoamOpacity = 0.1f;
        public int DropletCount = 12;
        public float DropletSpeed = 3.5f;
        public float DropletConeAngle = 45f;
        public float SplashSizeMultiplier = 0.4f;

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
            ConeAngle = Mathf.Clamp(ConeAngle, 0f, 90f);
            ParticleSize = Mathf.Clamp(ParticleSize, 0.1f, 5f);
            MaxAngularSpeed = Mathf.Clamp(MaxAngularSpeed, 0f, 1440f);
            ParticlesPerSecond = Mathf.Clamp(ParticlesPerSecond, 0f, 5000f);
            CutoffPlaneY = Mathf.Clamp(CutoffPlaneY, -2f, 20f);
            FoamOpacity = Mathf.Clamp01(FoamOpacity);
            DropletCount = Mathf.Clamp(DropletCount, 0, 100);
            DropletSpeed = Mathf.Clamp(DropletSpeed, 0f, 20f);
            DropletConeAngle = Mathf.Clamp(DropletConeAngle, 0f, 90f);
            SplashSizeMultiplier = Mathf.Clamp(SplashSizeMultiplier, 0f, 1f);
        }
    }
}
