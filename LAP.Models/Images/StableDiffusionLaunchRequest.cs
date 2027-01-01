namespace LAP.Models.Images;

public sealed record StableDiffusionLaunchRequest(
    string ExecutablePath,
    ImageGenerationRequest Generation);
