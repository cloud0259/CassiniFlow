using CassiniFlow.Domain.Models;

namespace CassiniFlow.Domain.Ports.Outbound;

/// <summary>
/// Port sortant de pilotage d'une caméra virtuelle basée sur une vidéo locale (façon SharpCap Test Camera).
/// </summary>
public interface ILocalVideoPlaybackControl
{
    /// <summary>
    /// Déclenché lorsque la lecture atteint la fin du fichier et reboucle au début.
    /// </summary>
    event Action? VideoLooped;

    /// <summary>
    /// Charge un fichier vidéo ou SER local pour la lecture en continu.
    /// </summary>
    bool LoadVideoFile(string filePath, out string? errorMessage);

    /// <summary>
    /// Retourne l'état instantané de la lecture vidéo locale.
    /// </summary>
    LocalVideoPlaybackState GetPlaybackState();

    /// <summary>
    /// Met en pause ou reprend l'émission de frames depuis la vidéo locale.
    /// </summary>
    void SetPaused(bool paused);

    /// <summary>
    /// Configure la lecture en boucle et la réinitialisation optionnelle du stack à chaque boucle.
    /// </summary>
    void SetLoop(bool loop, bool resetStackOnLoop);

    /// <summary>
    /// Configure la cadence de lecture (FPS natif, personnalisé, ou vitesse maximale).
    /// </summary>
    void SetPlaybackSpeed(LocalVideoPlaybackMode mode, double customFps);

    /// <summary>
    /// Définit une surcharge manuelle de la matrice Bayer (utile pour les AVI bruts non-débayérisés).
    /// </summary>
    void SetBayerOverride(LocalVideoBayerOverride bayerOverride);

    /// <summary>
    /// Positionne la tête de lecture sur une trame spécifique (0-based).
    /// </summary>
    void SeekFrame(int frameIndex);

    /// <summary>
    /// Avance ou recule d'un nombre de trames et émet la trame résultante même en pause.
    /// </summary>
    void StepFrame(int delta);

    /// <summary>
    /// Revient à la première trame (index 0) et l'émet.
    /// </summary>
    void Rewind();
}
