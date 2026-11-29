using CassiniFlow.Domain.Models;
using CassiniFlow.Domain.Ports.Outbound;
using CassiniFlow.Domain.Services;

namespace CassiniFlow.Domain.Ports.Inbound;

/// <summary>
/// Port entrant (Inbound Port) orchestrant une session de Live Stacking, l'affichage temps réel et le double enregistrement (Snapshot + SER).
/// </summary>
public interface ILiveStackingUseCase : IDisposable
{
    /// <summary>
    /// Événement déclenché lorsqu'une nouvelle image empilée (avec post-traitement d'affichage) et la télémétrie associée sont prêtes.
    /// </summary>
    event Action<AstroFrame, LiveStackingTelemetry>? FrameStacked;

    /// <summary>
    /// Événement enrichi incluant l'image principale et l'image de comparaison optionnelle pour le mode scindé Avant/Après.
    /// </summary>
    event Action<LiveDisplayOutput>? DisplayUpdated;

    /// <summary>
    /// Événement déclenché lorsqu'une erreur fatale survient sur la session ou la caméra.
    /// </summary>
    event Action<string>? SessionError;

    /// <summary>
    /// Événement déclenché à chaque changement d'état de l'enregistrement SER avancé (séquences, pause seeing, fin).
    /// </summary>
    event Action<SerRecordingStatus>? SerStatusChanged;

    /// <summary>
    /// Événement déclenché pendant la capture d'un Master Dark / Master Flat en direct.
    /// </summary>
    event Action<LiveCalibrationProgress>? CalibrationProgressChanged;

    /// <summary>
    /// Contrôleur optionnel de lecture vidéo locale si le pilote sous-jacent le supporte.
    /// </summary>
    ILocalVideoPlaybackControl? LocalVideoControl { get; }

    /// <summary>
    /// Contrôleur thermique optionnel (TEC / Ventilateur / Anti-buée) si le pilote caméra le supporte.
    /// </summary>
    ICameraThermalControl? ThermalControl { get; }

    /// <summary>
    /// Liste les caméras détectées par le pilote sous-jacent.
    /// </summary>
    IReadOnlyList<CameraDeviceInfo> DiscoverCameras();

    /// <summary>
    /// Connecte une caméra par son identifiant.
    /// </summary>
    bool ConnectCamera(string cameraId);

    /// <summary>
    /// Déconnecte la caméra active et arrête la session.
    /// </summary>
    void DisconnectCamera();

    bool IsConnected { get; }
    bool IsRunning { get; }
    bool IsRecordingSer { get; }
    bool IsStackingPaused { get; }
    LiveCalibrationMode CalibrationCaptureMode { get; }
    bool HasMasterDark { get; }
    bool HasMasterFlat { get; }
    bool HasGhostFrame { get; }
    CameraDeviceInfo? ConnectedCamera { get; }

    /// <summary>
    /// Démarre l'acquisition caméra et la boucle de Live Stacking.
    /// </summary>
    void StartSession(CameraStreamConfig streamConfig, LiveStackingOptions stackingOptions);

    /// <summary>
    /// Arrête l'acquisition caméra et la boucle de Live Stacking.
    /// </summary>
    void StopSession();

    /// <summary>
    /// Réinitialise immédiatement le buffer glissant Top-K et l'accumulateur (Reset Stack).
    /// </summary>
    void ResetStack();

    /// <summary>
    /// Met à jour à chaud les paramètres du moteur de Live Stacking (sharpening, ADC, taille du buffer, seuils) et rafraîchit l'affichage.
    /// </summary>
    void UpdateStackingOptions(LiveStackingOptions options);

    /// <summary>
    /// Met à jour à chaud les paramètres d'exposition, gain et balance des blancs de la caméra.
    /// </summary>
    void UpdateCameraControls(double exposureMs, int gain, int offset, int wbR, int wbB, bool autoExp = false, bool autoGain = false);

    /// <summary>
    /// Sauvegarde instantanément l'empilement courant en 16-bit brut (FITS/TIFF), en PNG 8-bit avec accentuation, et optionnellement en TIFF 16-bit avec ondelettes.
    /// </summary>
    LiveSnapshotResult TakeSnapshot(string outputDirectory, string filePrefix = "LiveStack", bool preferFitsOverTiff = true, bool exportSharpened16Bit = false);

    /// <summary>
    /// Démarre l'enregistrement continu du flux caméra brut vers un fichier .SER en arrière-plan.
    /// </summary>
    string StartBackgroundSerRecording(string outputDirectory, string filePrefix = "Capture");

    /// <summary>
    /// Arrête et finalise l'enregistrement du fichier .SER en arrière-plan.
    /// </summary>
    string? StopBackgroundSerRecording();

    /// <summary>
    /// Active ou désactive la pause de l'empilement tout en conservant le flux caméra, la prévisualisation et les mesures en direct.
    /// </summary>
    void SetStackingPaused(bool paused);

    /// <summary>
    /// Lance la capture en direct de <paramref name="frameCount"/> trames Dark pour construire un Master Dark.
    /// </summary>
    Task StartLiveDarkCaptureAsync(int frameCount);

    /// <summary>
    /// Lance la capture en direct de <paramref name="frameCount"/> trames Flat pour construire un Master Flat.
    /// </summary>
    Task StartLiveFlatCaptureAsync(int frameCount);

    /// <summary>
    /// Annule la capture de calibration en direct en cours.
    /// </summary>
    void CancelLiveCalibrationCapture();

    /// <summary>
    /// Supprime le Master Dark actif du moteur de calibration en direct.
    /// </summary>
    void ClearLiveMasterDark();

    /// <summary>
    /// Supprime le Master Flat actif du moteur de calibration en direct.
    /// </summary>
    void ClearLiveMasterFlat();

    /// <summary>
    /// Calcule et applique automatiquement les bornes Black/White d'affichage (Auto-Stretch).
    /// </summary>
    AutoStretchResult ComputeAndApplyAutoStretch();

    /// <summary>
    /// Calcule et applique automatiquement les gains R/G/B de balance des blancs d'affichage.
    /// </summary>
    AutoWhiteBalanceResult ComputeAndApplyAutoWhiteBalance(AutoWhiteBalanceMode? mode = null);

    /// <summary>
    /// Réinitialise les réglages d'histogramme (Black/White/Gamma) et de balance des blancs d'affichage.
    /// </summary>
    void ResetDisplayHistogramAndWb();

    /// <summary>
    /// Réinitialise le score pic mémorisé de l'assistant de mise au point.
    /// </summary>
    void ResetFocusAssistantPeak();

    /// <summary>
    /// Réinitialise l'historique du moniteur de seeing.
    /// </summary>
    void ResetSeeingMonitor();

    /// <summary>
    /// Capture l'image courante comme image fantôme de référence (Ghosted Image Alignment).
    /// </summary>
    bool CaptureCurrentAsGhostFrame();

    /// <summary>
    /// Supprime l'image fantôme de référence active.
    /// </summary>
    void ClearGhostFrame();

    /// <summary>
    /// Réinitialise l'historique cumulé du graphique de dérive (Drift Graph).
    /// </summary>
    void ResetDriftGraph();

    /// <summary>
    /// Démarre une session d'enregistrement SER avancée (limites, séquences multi-captures, nommage WinJUPOS, sidecar, déclenchement par seeing).
    /// </summary>
    Task<IReadOnlyList<string>> StartAdvancedSerRecordingAsync(SerCaptureOptions options, CancellationToken cancellationToken = default);

    /// <summary>
    /// Force l'enregistrement et la finalisation idempotente immédiate de la capture SER active (et du sidecar).
    /// </summary>
    Task EmergencySaveAsync();

    /// <summary>
    /// Version synchrone thread-safe et idempotente de <see cref="EmergencySaveAsync"/>.
    /// </summary>
    void EmergencySave();
}
