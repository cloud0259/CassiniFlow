# CONTEXTE DU PROJET — CassiniFlow

## 1. Présentation Générale
**CassiniFlow** est une suite logicielle moderne, haute performance et multiplateforme (**.NET 10 / C# 14 / Avalonia UI 12.1.5 / CLI**) dédiée à l'imagerie astronomique planétaire, lunaire et solaire (*lucky imaging* hors-ligne, empilement multi-zones, *Live Stacking* en temps réel et automatisation d'observatoire).

L'application gère l'ingestion de séquences brutes volumineuses (SER, FITS, AVI/MP4/MOV) ou de flux caméras en direct (ZWO ASI, ASCOM Alpaca), la détection/centrage, l'analyse du seeing, le tri qualité, la calibration (Dark/Flat/Flat-Dark), la dérotation de champ 2D (Alt-Az / Dobson), l'empilement multi-zones (avec Drizzle et ondelettes temps réel), l'export FITS/TIFF/PNG/SER et le pilotage matériel (monture, focuser, roue à filtres).

---

## 2. État Actuel & Fonctionnalités Implémentées

### Modes de Workflow (4 modes)
1. **Prétraitement seul** (`PreProcessingOnly`) : stabilisation, débayérisation, calibration, tri qualité et export SER/FITS/TIFF.
2. **Empilement seul** (`StackingOnly`) : alignement multi-points (AP) et empilement avec Drizzle sur séquences brutes ou prétraitées.
3. **Flux direct tout-en-un** (`DirectStreamAllInOne`) : prétraitement et empilement multi-zones enchaînés.
4. **Live Stacking *(Preview)*** (`LiveStacking`) : acquisition caméra ou relecture vidéo locale en direct, empilement glissant Top-K, traitement par ondelettes temps réel, dock d'analyse et automatisation matériel.

### Formats & Codecs (Entrées / Sorties)
- **SER (Lucam Recorder)** : lecture/écriture haute performance 8-bit et 16-bit (Mono, RGB, Bayer RAW) avec horodatages UTC par trame (SER v3).
- **FITS** : lecture et écriture FITS mono et couleur 16-bit / 32-bit.
- **TIFF & PNG** : export TIFF 16-bit (brut et accentué aux ondelettes) et aperçus PNG 8-bit.
- **Flux Vidéos Universels (AVI, MP4, MOV)** : décodage via `OpenCvSharp4` et transcodage/fallback via `FFmpeg` CLI.
- **WinJUPOS & Sidecars** : génération de noms de fichiers normés WinJUPOS (`YYYY-MM-DD-HHMM_S-System`) et sidecars `.CameraSettings.txt`.

### Moteur Hors-Ligne & Empilement Multi-Zones
- **Débayérisation** : matrices `RGGB`, `BGGR`, `GBRG`, `GRBG` (Bilinéaire, HQ Linear, Malvar-He-Cutler).
- **Détection, Centrage & Dérotation de champ 2D** :
  - Détection du limbe, centre de gravité sub-pixel (CoG), mesure du diamètre apparent (`PlanetSizeAnalyzer`) et alignement rotationnel (`AutoRotationAligner`).
  - **Dérotation de champ 2D Alt-Az / Dobson** (`FieldDerotationEngine`) : calcul exact de l'angle parallactique $q(t) - q(t_{\text{ref}})$ avec prise en charge de la parité miroir optique (`IsMirrorInverted`).
- **Timeline Qualité & Rétention Unifiée** :
  - Scan rapide multi-algorithmes (*Gradient*, *Histogramme de crête*), graphique temporel/trié (`QualityTimelineUseCase`) et tas min borné (*Single-Pass Bounded Top-K Min-Heap*, < 900 Mo RAM).
  - Règles de rétention unifiées (`FrameRetentionRule`) par pourcentage ou nombre fixe de trames (Tiers 1 à 3).
- **Empilement Multi-Zones & Comparateur** :
  - Grille AP multi-échelle adaptative avec élagage du fond de ciel et persistance par vidéo.
  - **Drizzle 1.5× / 3.0×**, normalisation et comparateur de tiers empilés (*Frame Comparator*).
- **Calibration & Modes Batch / Join** : Master Dark, Master Flat, Flat-Dark, suppression pixels chauds, modes *Lot* et *Fusion*.

### Live Stacking Studio *(Preview)* (Lots 1 à 4)
- **Lot 1 — Cœur Live & Ondelette** : buffer glissant Top-K, Sigma-Clipping, alignement hybride CoG/Surface, ondelettes À Trous 6 niveaux (`L1–L6`) avec comparaison Avant/Après, filtre bilatéral, déconvolution RL/Wiener, solaire H-Alpha, Histogramme RVB (Auto-Stretch, Auto-WB), Focus Assistant (5 stratégies), Moniteur de Seeing (auto-seuil & déclencheur SER), indicateur/correction ADC, calibration Live et enregistrement `.SER` avancé avec `EmergencySave`.
- **Lot 2 — Viewer, Cadrage & Display FX** : ROI souris + Auto-ROI Tracking, lecture pixel temps réel, réticules & analyseur de collimation, effets d'affichage (canaux, négatif, miroirs, rotation), Ghost Overlay et Drift Graph.
- **Lot 3 — Caméras, Thermique & Profils** : ZWO ASI natif, **ASCOM Alpaca Camera REST** multiplateforme, détection optionnelle SDKs tiers, lecteur vidéo local (`LocalVideoCameraDriver`), contrôle thermique TEC (`ICameraThermalControl`), profils JSON (`JsonLiveCaptureProfileStore`), reconnexion USB automatique, simulateurs masqués par défaut (`ShowSimulatedCameras == false`).
- **Lot 4 — Matériel d'Observatoire & Automatisation** : Monture, Focuser et Roue à filtres via **ASCOM Alpaca REST** et **ZWO EFW** natif (+ simulateurs complets), *Feature Tracking* en boucle fermée, Autofocus courbe en V (`AutofocusVCurveFitter`), Séquenceur planétaire L-R-G-B et Planificateur de mosaïque en serpentin (`MosaicGridPlanner`).

### Interfaces Utilisateur & Ergonomie
- **CassiniFlow.Desktop (Avalonia 12.1.5)** :
  - Pattern MVVM (`CommunityToolkit.Mvvm`), support natif Windows et Linux (WSLg).
  - Viewers isolés par mode (`AstroViewerControl` avec `IsLiveViewer`), barre de workflow verrouillable pendant les sessions actives, menu principal dynamique selon le mode/état.
  - Thèmes *Deep Space (Sombre)*, *Clean Lab (Clair)* et *Night Vision (Rouge)*.
  - Bilinguisme FR/EN (`Loc.cs`), fenêtre Paramètres repensée à barre latérale (*Performances & CPU*, *Caméras & Matériel*, *Profils & Données*), Import/Export de profils, tutoriel interactif et badges d'aide `?` (`HelpBadge`) sans clignotement sur tous les accordéons.
- **CassiniFlow.Cli** : exécutable CLI pour l'automatisation en script et batch headless.

### Architecture Hexagonale & DDD
- **`CassiniFlow.Domain`** : Entités (`AstroFrame`, `LiveStackingModels`, `LiveLot3Models`, `LiveLot4Models`), Services purs sans framework (`ImageProcessor`, `StabilisationAndQualityEngine`, `PlanetSizeAnalyzer`, `AutoRotationAligner`, `FieldDerotationEngine`, `LiveStackingEngine`, `PlanetaryAutomationServices`), Ports Inbound et Outbound.
- **`CassiniFlow.Application`** : Use cases (`RunPipelineUseCase`, `PreviewFrameUseCase`, `MeasurePlanetUseCase`, `MeasureOrientationUseCase`, `QualityTimelineUseCase`, `LiveStackingSessionUseCase`, `ObservatoryAutomationUseCase`).
- **`CassiniFlow.Infrastructure`** : Codecs (`SerFile`, `FitsFile`, `BmpAndAviWriter`), Adapters (`UniversalMediaReader`, `FfmpegCliBackend`, `PipelineRunner`, `MultiZoneStackingPipelineRunner`, `ZwoAsiHardwareCameraDriver`, `ZwoEfwFilterWheelDriver`, `AscomAlpacaCameraDriver`, `AscomAlpacaHardwareAdapters`, `LocalVideoCameraDriver`, `SyntheticCameraDriver`, `SimulatedObservatoryHardware`), Serialization (`ProfileSerializer`, `JsonLiveCaptureProfileStore`, `WinJuposHelper`).
- **`CassiniFlow.Desktop` & `CassiniFlow.Cli`** : Driving adapters.
- **`CassiniFlow.Tests`** : 280 tests unitaires et d'intégration xUnit (incluant parité FR/EN et validation automatique des clés `.axaml`).
