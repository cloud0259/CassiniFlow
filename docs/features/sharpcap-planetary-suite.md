# FEUILLE DE ROUTE — SUITE PLANÉTAIRE TEMPS RÉEL (LOTS 1 À 4)

> **Document de Feuille de Route & Suivi d'Implémentation**  
> **Branche cible** : `feat/issue-83-live-stacking`  
> **Statut global** : **Suite Planétaire Complète — Lots 1, 2, 3 & 4 Terminés** ✅  
> **Socle technique** : .NET 10 (`net10.0`) / C# 14 / Avalonia UI `12.1.5` / Architecture Hexagonale & DDD

---

## 1. Vision & Contexte Stratégique

### 1.1 Objectif de la Suite Planétaire
**CassiniFlow** dispose déjà d'un moteur de prétraitement *lucky imaging* hors-ligne (codecs SER/FITS/vidéo, détection planétaire, tri qualité, calibration et nommage astronomique horodaté) ainsi que d'une première base de Live Stacking (`LiveStackingEngine`, `LiveStackingSessionUseCase`, `ZwoAsiHardwareCameraDriver`, `LocalVideoCameraDriver`, `SyntheticCameraDriver`).

Cette feuille de route structure l'évolution de CassiniFlow vers une **suite complète d'acquisition et d'analyse planétaire en temps réel**, selon les standards ergonomiques d'**acquisition planétaire temps réel**, tout en restant multiplateforme (Windows / Linux), 100 % bilingue (FR/EN) et conforme à l'architecture hexagonale du dépôt.

### 1.2 Découpage Macroscopique (Lots 1 → 4)

| Lot | Intitulé | Périmètre fonctionnel clé | Statut | Priorité |
| :--- | :--- | :--- | :--- | :--- |
| **Étape 0** | Prérequis & Checkpoint Git | Commit local propre sur `feat/issue-83-live-stacking` (`89568d6`), exclusions `.stitch/` et artefacts lourds | **Terminé** | Prérequis |
| **Lot 1** | **Cœur Planétaire & Live Stacking** | Analyse Live (Histogramme RGB, Auto-Stretch, Auto-WB, Over-Exposed, Pause), Focus Assistant (5 stratégies), Seeing Monitor (auto-seuil & déclencheur), Indicateur visuel ADC, Calibration Live (Dark/Flat/Hot-Cold/Banding), Améliorations non-destructives (Bilatéral, Déconvolution RL/Wiener, H-Alpha), Capture SER avancée (limites, séquences, nommage horodaté UTC, `.CameraSettings.txt`, `EmergencySave`), UI Avalonia NightVision-safe & FR/EN, Tests xUnit & `Saturn.ser` | **Terminé ✅** | **P0** |
| **Lot 2** | **Viewer, Cadrage & Display FX** | ROI souris + Auto-ROI Tracking, Pixel Readout temps réel, Réticules & Collimation, Display FX (canaux, Négatif, Flip H/V, Rotation, Ghosted Image), Drift Graph | **Terminé ✅** | P1 |
| **Lot 3** | **Caméras & Profils** | ASCOM Alpaca Camera REST cross-platform, SDKs natifs optionnels (Player One, QHY, ToupTek, SVBony), gestion thermique TEC, Profils de capture, reconnexion USB automatique, simulateurs complets & option simulateurs dans Paramètres (désactivée par défaut) | **Terminé ✅** | P1 |
| **Lot 4** | **Matériel & Automatisation Planétaire** | ASCOM Alpaca + ZWO EFW (Monture, Focuser, Roue à filtres) + simulateurs complets, Feature Tracking, Autofocus courbe en V, Séquenceur Planétaire, Mosaïque Lunaire/Solaire | **Terminé ✅** | P2 |

---

## 2. Prérequis & État Initial (Étape 0)

- [x] **Étape 0 — Checkpoint Git local sur `feat/issue-83-live-stacking`** :
  - État initial sauvegardé localement par le commit `89568d6` (*Conventional Commits*) sur `feat/issue-83-live-stacking`.
  - Exclusion stricte de `.stitch/` et de tous les fichiers volumineux/artefacts (`.ser`, `.fit`, `.fits`, `publish/`, `cassiniflow_output/`).
  - Aucun `git push` ni `git merge` distant effectué (travail strictement local conformément au workflow du dépôt).

---

## 3. Lot 1 — Cœur Planétaire & Live Stacking (Scope Courant)

Le **Lot 1** constitue le noyau temps réel indispensable à une session d'acquisition planétaire complète, du flux brut de caméra jusqu'à l'affichage traité et l'enregistrement SER sécurisé.

### 3.1 Flux de Traitement Temps Réel du Lot 1

```
[Source Caméra / Vidéo / Synthétique]
          │
          ▼
[1. Calibration Live] ──► Capture 1-clic Dark / Flat (N frames) ou Application temps réel
   (LiveCalibrationProcessor : Master Dark, Master Flat, Hot/Cold, Banding H/V)
          │
          ▼
[2. Analyse Live & Métriques] (Zero-Alloc sur Span<T> / ArrayPool)
   ├── Histogramme RGB 256 bins + Percentiles (LiveHistogramData)
   ├── Focus Assistant (5 stratégies) ──► Courbe & Pic (LiveFocusAssistantService)
   ├── Seeing Monitor (qualité glissante + Auto-Threshold) ──► Gate ShouldRecordFrame
   └── Mesure Dispersion Atmosphérique ──► AdcAlignmentMeasurement (DxR/DyR/DxB/DyB)
          │
          ├───────────────────────────────────────────────────────────┐
          ▼ (Si !IsStackingPaused)                                    ▼ (Flux brut calibré)
[3. Empilement & Dérotation / ADC]                         [4. Capture SER Avancée]
   (LiveStackingEngine : Alignement,                          (LiveStackingSessionUseCase :
    Sigma Clipping, Rolling Buffer)                            Limites, Séquences, Nommage UTC,
          │                                                    Seeing Gate, .CameraSettings.txt,
          ▼                                                    EmergencySave)
[5. Améliorations Non-Destructives Affichage]
   (LiveEnhancementProcessor + Auto-Stretch + Auto-WB + Highlight Over-Exposed)
   (Filtre Bilatéral, Déconvolution RL/Wiener luminance, Colorisation Solaire H-Alpha)
          │
          ▼
[6. Rendu UI Avalonia NightVision-Safe]
   (FrameViewerView + LiveHistogramControl + LiveMetricGraphControl + AdcAlignmentIndicatorControl)
```

### 3.2 Suivi Détaillé des Tâches du Lot 1 (Tâches 1.1 à 1.7)

| ID | Tâche | Statut | Couches & Fichiers Principaux |
| :--- | :--- | :--- | :--- |
| **1.1** | Analyse Live, Histogramme RGB & Pause Empilement | `[x]` Terminé | `Domain` (`LiveHistogramData.cs`, `LiveAnalysisServices.cs`, `LiveStackingModels.cs`, `LiveStackingEngine.cs`) |
| **1.2** | Focus Assistant (5 stratégies), Seeing Monitor & Indicateur ADC | `[x]` Terminé | `Domain` (`LiveAnalysisServices.cs`, `AtmosphericDispersionCorrector.cs`, `LiveStackingModels.cs`) |
| **1.3** | Calibration Live (Dark, Flat, Hot/Cold, Banding H/V) | `[x]` Terminé | `Domain` (`LiveCalibrationProcessor.cs`, `MasterFrameAccumulator.cs`, `ImageProcessor.cs`, `LiveStackingEngine.cs`) |
| **1.4** | Améliorations Non-Destructives (Bilatéral, Déconvolution, H-Alpha) | `[x]` Terminé | `Domain` (`LiveEnhancementProcessor.cs`, `LiveStackingEngine.cs`, `LiveStackingModels.cs`) |
| **1.5** | Capture SER Avancée, Sidecar `.CameraSettings.txt`, Nommage horodaté UTC & `EmergencySave` | `[x]` Terminé | `Domain` (Ports & helper de nommage horodaté), `Application` (`LiveStackingSessionUseCase.cs`), `Infrastructure` (`SerRecorderFactoryAdapter.cs`) |
| **1.6** | UI Avalonia NightVision-Safe, Contrôles Custom & Traductions FR/EN | `[x]` Terminé | `Desktop` (`Controls/*`, `Views/*`, `MainWindowViewModel.LiveStacking.cs`), `Domain/Localization/Languages/{fr,en}.json` |
| **1.7** | Tests Automatisés xUnit, Build 0 Warning & Vérification `Saturn.ser` | `[x]` Terminé | `Tests` (`tests/CassiniFlow.Tests/LiveStackingLot1Tests.cs`), vérification `D:\Astro\test\2026-10-01-2238_8-Saturn.ser` |

---

#### Tâche 1.1 — Analyse Live, Histogramme RGB & Contrôle d'Empilement (`[ ]` En cours)
- [ ] **`LiveHistogramData.cs` (`CassiniFlow.Domain/Models/`)** :
  - Histogramme temps réel sur **256 bins** pour les canaux **Red, Green, Blue et Luminance**.
  - Calcul **zero-allocation** sur instance réutilisable (`Compute(...)`), avec extraction simultanée des bornes `Min8Bit`, `Max8Bit`, des percentiles `PercentileLow8Bit` / `PercentileHigh8Bit` et du pourcentage de pixels saturés (`SaturatedPercent`).
- [ ] **`LiveAnalysisServices.cs` (`CassiniFlow.Domain/Services/`)** :
  - **Auto-Stretch** par percentiles bas/haut pour maximiser la dynamique d'affichage sans altérer les données brutes.
  - **Auto White Balance (Auto-WB)** : modes *Gray-World* et *Planetary* (calcul de gains `GainR`, `GainG`, `GainB` normalisés).
- [ ] **Highlight Over-Exposed** :
  - Surlignage en rouge vif dans le buffer de rendu (`RenderDisplayFrame`) des pixels atteignant ou dépassant le seuil de saturation configurable (`OverExposedThreshold8Bit`), garantissant l'alerte immédiate contre le clipping capteur.
- [ ] **Pause / Reprise Indépendante de l'Empilement (`IsStackingPaused`)** :
  - Ajout dans `LiveStackingOptions` / `LiveStackingEngine` et `ILiveStackingUseCase` d'une bascule permettant de figer l'accumulation tout en conservant le flux caméra live, l'histogramme, le Focus Assistant, le Seeing Monitor et la capture SER actifs.

#### Tâche 1.2 — Focus Assistant, Seeing Monitor & Indicateur Visuel ADC (`[ ]` En cours)
- [ ] **`LiveFocusAssistantService` (`CassiniFlow.Domain/Services/LiveAnalysisServices.cs`)** :
  - Implémentation de **5 stratégies** sélectionnables (Pattern *Strategy*) :
    1. `ContrastEdge` : énergie de contour / gradient local sur la cible.
    2. `FourierDetail` : contenu fréquentiel hautes fréquences (détails fins planétaires/lunaires).
    3. `HistogramRange` : étendue dynamique utile de la cible.
    4. `MultiStarFwhm` : estimation de finesse multi-étoiles / points brillants (FWHM).
    5. `Bahtinov` : asymétrie des aigrettes de masque de Bahtinov pour mise au point sur étoile de référence.
  - Historique glissant borné et mémorisation du score pic (`PeakScore`) avec commande `ResetPeak()`.
- [ ] **`LiveSeeingMonitorService` (`CassiniFlow.Domain/Services/LiveAnalysisServices.cs`)** :
  - Calcul de la courbe de seeing glissante et de sa moyenne mobile (`RollingAverage`).
  - Mode **Auto-Threshold** (seuil auto-adaptatif calculé dynamiquement sur l'historique ou pourcentage réglable) + seuil manuel.
  - Émission de l'état déclencheur booléen `ShouldRecordFrame` exploitable par l'affichage et le déclenchement SER.
- [ ] **`AtmosphericDispersionCorrector.cs` (`CassiniFlow.Domain/Services/`)** :
  - Exposition du Value Object `AdcAlignmentMeasurement(double DxR, double DyR, double DxB, double DyB, double AngleDeg, double MagnitudePx, bool IsAligned)` et de la méthode `MeasureAlignment(...)` afin de piloter en temps réel l'indicateur visuel de réglage des prismes de l'ADC physique.

#### Tâche 1.3 — Calibration Live (`[ ]` En cours)
- [ ] **`LiveCalibrationProcessor` (`CassiniFlow.Domain/Services/LiveCalibrationProcessor.cs`)** :
  - Soustraction du **Master Dark** et division par le **Master Flat** normalisé.
  - Suppression des **pixels chauds et froids** (*Hot/Cold Pixels*) via seuil paramétrable.
  - **Banding Suppression** horizontal et/ou vertical (correction de lignes/colonnes pour capteurs CMOS à bruit de bande).
  - **Capture 1-clic de N frames Dark ou Flat en live** (`StartDarkCapture(int)`, `StartFlatCapture(int)`, `CancelCalibrationCapture()`, `ClearMasterDark()`, `ClearMasterFlat()`), réutilisant `MasterFrameAccumulator` et `ImageProcessor` avec propagation des métadonnées Bayer.
  - Intégration directe en tête de `LiveStackingEngine.ProcessFrame`.

#### Tâche 1.4 — Améliorations Visuelles Non-Destructives (`[ ]` En cours)
- [ ] **`LiveEnhancementProcessor` (`CassiniFlow.Domain/Services/LiveEnhancementProcessor.cs`)** :
  - **Filtre Bilatéral rapide** préservant les contours (*edge-preserving denoising*) pour lisser le bruit atmosphérique haute fréquence sans empâter les bandes nuageuses ou cratères.
  - **Déconvolution légère sur luminance** (modes `RichardsonLucy` et `Wiener`) pour rehausser la netteté apparente pendant l'inspection en direct.
  - **Colorisation Solaire H-Alpha** (palette fausse couleur sur flux monochrome H-Alpha pour le contraste des protubérances et filaments).
  - Exécution strictement **non-destructive** dans `LiveStackingEngine.RenderDisplayFrame` (utilisation de buffers `ArrayPool<float>.Shared`, sans jamais modifier les frames accumulées ni le flux SER enregistré).

#### Tâche 1.5 — Capture SER Avancée & Robustesse (`[ ]` En cours)
- [ ] **Contrats & Services (`ILiveStackingUseCase.cs`, `ISerRecorderFactory.cs`, helper de nommage horodaté)** :
  - Configuration structurée `SerCaptureOptions` dans `CassiniFlow.Domain`.
  - Promotion d'un helper pur de nommage astronomique horodaté dans `CassiniFlow.Domain` (avec délégation conservée côté `Infrastructure` pour compatibilité ascendante) afin de respecter la frontière `Application` → `Domain` uniquement.
- [ ] **Orchestration (`LiveStackingSessionUseCase.cs` & `SerRecorderFactoryAdapter.cs`)** :
  - Modes de limite : `Unlimited`, `FrameLimited` (nombre max de frames), `TimeLimited` (durée max en secondes).
  - **Séquences multi-captures** : enregistrement automatique de $N$ vidéos consécutives avec pause inter-capture configurable.
  - **Nommage astronomique horodaté automatique** (`YYYY-MM-DD-HHMM_S-Target`) basé sur le point milieu ou l'horodatage UTC de capture.
  - **Écriture sidecar `.CameraSettings.txt`** alignée sur les clés reconnues par `AstroMetadataExtractor` (`[Instrument]`, `Colour Space`, `Bayer`, `Exposure`, `Gain`, `Offset`, `Start`, etc.) pour une réingestion transparente dans CassiniFlow.
  - **Filtrage / Déclenchement par Seeing Monitor** (`UseSeeingMonitorTrigger`) : mise en pause/reprise automatique de l'écriture SER selon `ShouldRecordFrame`.
  - **`EmergencySave()`** : sauvegarde d'urgence thread-safe et idempotente finalisant l'en-tête SER (`FrameCount`, trailer UTC) et le fichier `.CameraSettings.txt` en cas d'arrêt brutal ou de fermeture de fenêtre.

#### Tâche 1.6 — UI Avalonia (NightVision-Safe) & Traductions FR/EN (`[ ]` En cours)
- [ ] **Contrôles Custom Avalonia `12.1.5` (`src/CassiniFlow.Desktop/Controls/`)** :
  - `LiveHistogramControl.cs` : tracé des courbes RGB / Luminance en échelle linéaire ou logarithmique, curseurs interactifs **Black / Mid / White**, boutons **Auto-Stretch**, **Auto-WB**, **Reset**.
  - `LiveMetricGraphControl.cs` : graphe temps réel partagé/paramétrable pour le **Focus Assistant** (avec ligne de pic) et le **Seeing Monitor** (avec ligne de seuil auto/manuel et indicateur de déclenchement).
  - `AdcAlignmentIndicatorControl.cs` : cible visuelle des décalages chromatiques R / G / B + flèche vectorielle d'angle et d'amplitude + indicateur d'alignement optimal.
  - **Sécurité NightVision** : détection dynamique de `ActualThemeVariant == ThemeService.NightVisionVariant` et résolution des ressources de `App.axaml` (`AppConsoleLogBg`, `AppBorderBrush`, `AppTextPrimary`, `AppAccent`, palette rouge `cassiniflow-theme-palette.json`), avec repli sûr lorsque `Application.Current` est nul en tests unitaires.
- [ ] **Vues & ViewModel (`src/CassiniFlow.Desktop/`)** :
  - Intégration dans `Views/LiveStackingOptionsView.axaml` (cartes accordéons Calibration, Améliorations, Capture SER avancée, Focus/Seeing/ADC).
  - Intégration dans `Views/FrameViewerView.axaml` (barre HUD live : Pause empilement, Highlight Over-Exposed, indicateurs Focus/Seeing/ADC, statut séquence SER).
  - Raccordement MVVM dans `ViewModels/MainWindowViewModel.LiveStacking.cs` avec coalescence sur le thread UI (`DispatcherPriority.Background`) et appel à `EmergencySave()` à la fermeture.
- [ ] **Localisation Bilingue FR/EN (`src/CassiniFlow.Domain/Localization/Languages/`)** :
  - Ajout de toutes les clés `LiveStacking.*` avec parité stricte à 100 % entre `fr.json` et `en.json`.

#### Tâche 1.7 — Tests Automatisés, Compilation & Vérification Terrain (`[ ]` En cours)
- [ ] **Suite de tests xUnit dédiée (`tests/CassiniFlow.Tests/`)** :
  - Couverture déterministe via `SyntheticAstroGenerator` de toutes les briques du Lot 1 (Tâches 1.1 à 1.6) : histogramme zero-alloc, Auto-Stretch, Auto-WB, Highlight Over-Exposed, Pause empilement, 5 stratégies Focus Assistant, Seeing Monitor auto-threshold & trigger, `AdcAlignmentMeasurement`, Calibration Dark/Flat/Hot-Cold/Banding & capture N frames, Bilatéral/RL/Wiener/H-Alpha non-destructif, limites/séquences/nommage horodaté/sidecar/`EmergencySave()`, contrôles Avalonia en mémoire et parité `fr.json`/`en.json`.
- [ ] **Build & Tests sans régression** :
  - `dotnet build CassiniFlow.slnx --nologo` avec **0 erreur et 0 avertissement**.
  - `dotnet test` à **100 % de réussite**.
- [ ] **Vérification sur jeu de données réel (`D:\Astro\test\2026-10-01-2238_8-Saturn.ser`)** :
  - Exécution d'un test d'intégration conditionnel (si le fichier existe localement, format 640×480 `BayerGrbg`, 12 085 frames) validant le pipeline complet du Lot 1 (histogramme, focus, seeing, mesure ADC, enhancements, enregistrement SER).

---

## 4. Feuille de Route Ultérieure (Lots 2 à 4)

Les lots suivants seront planifiés et exécutés après validation complète et clôture du Lot 1.

### 4.1 Lot 2 — Viewer, Cadrage & Display FX (Ultérieur)
- **ROI à la souris & Auto-ROI Tracking** :
  - Sélection rectangulaire directe de la Région d'Intérêt (ROI) sur `AstroViewerControl` (presets et dessin libre).
  - **Auto-ROI Tracking** : recentrage automatique de la fenêtre ROI hardware/software autour du centroïde planétaire détecté pour maximiser le débit FPS tout en compensant la dérive de monture.
- **Pixel Readout (Inspecteur de Pixels)** :
  - Lecture instantanée sous le curseur : coordonnées capteur $(X, Y)$, valeurs brutes ADU 8-bit/16-bit par canal $(R, G, B)$ ou luminance, moyenne sur voisinage $3\times3$ / $5\times5$.
- **Réticules & Aides de Collimation** :
  - Superposition vectorielle paramétrable (croix de centrage, cercles concentriques, anneaux de collimation sur étoile défocalisée, gabarits d'alignement optique).
- **Display FX (Effets d'Affichage Non-Destructifs)** :
  - Isolation / permutation des canaux R, G, B ou Luminance.
  - Mode **Négatif** (utile pour l'inspection des protubérances solaires et faibles détails lunaires).
  - **Flip Horizontal / Vertical** et rotation d'affichage $90^\circ/180^\circ/270^\circ$.
  - **Ghosted Image** : superposition semi-transparente d'une image de référence pour recadrer exactement une planète, une tache solaire ou une région lunaire entre deux sessions ou après méridien.
- **Drift Graph (Graphe de Dérive)** :
  - Tracé temporel du déplacement $(\Delta X, \Delta Y)$ du centroïde cible permettant d'évaluer l'erreur périodique ou la mise en station avant capture.

### 4.2 Lot 3 — Caméras & Profils (Ultérieur)
- **ASCOM Alpaca Camera (REST Cross-Platform)** :
  - Client HTTP/JSON natif compatible Windows/Linux/macOS (découverte UDP Alpaca + pilotage complet exposition, gain, offset, binning, ROI, refroidissement, lecture d'image `ImageArray`).
- **SDKs Natifs Optionnels (Multi-Constructeurs)** :
  - Adaptateurs dédiés en complément de `ZwoAsiHardwareCameraDriver` : **Player One**, **QHYCCD**, **ToupTek** et **SVBony** (chargement dynamique sécurisé des bibliothèques natives si présentes sur le poste).
- **Gestion Thermique Caméra** :
  - Consigne de température du capteur (TEC), suivi en temps réel de la température et du pourcentage de puissance du refroidisseur, alerte de stabilité thermique.
- **Profils de Capture** :
  - Sauvegarde, chargement et bascule rapide de profils complets par couple télescope/cible (Jupiter, Saturne, Lune, Soleil H-Alpha, calibration) incluant réglages caméra, ROI, calibration live et options SER.
- **Reconnexion USB Automatique** :
  - Surveillance de santé du flux caméra et reprise transparente de session en cas de micro-coupure USB.
- **Simulateurs Complets** :
  - Extension de `SyntheticCameraDriver` avec simulation réaliste de dérive de monture, turbulence atmosphérique variable (seeing), bruit de lecture/thermique, vignettage et rotation planétaire.

### 4.3 Lot 4 — Matériel & Automatisation Planétaire (Ultérieur)
- **Monture, Focuser & Roue à Filtres (ASCOM Alpaca + ZWO EFW + Simulateurs)** :
  - Ports sortants dédiés dans `CassiniFlow.Domain` pour `IMountController`, `IFocuserController` et `IFilterWheelController`.
  - Adaptateurs ASCOM Alpaca REST cross-platform + support natif **ZWO EFW** + simulateurs complets pour tests hors-ligne et démonstrations.
- **Feature Tracking (Guidage Planétaire / Solaire / Lunaire)** :
  - Boucle fermée utilisant le suivi de limbe ou la corrélation de surface (`ISurfaceCorrelator`) pour envoyer des impulsions de rattrapage (*PulseGuide* / vitesses fines) à la monture et maintenir la cible immobile.
- **Autofocus Automatique par Courbe en V** :
  - Balayage motorisé du focuser couplé au `LiveFocusAssistantService` (régression hyperbolique / courbe en V) avec positionnement automatique au meilleur point de focalisation.
- **Séquenceur Planétaire** :
  - Enchaînement automatisé multi-filtres / multi-captures (ex. séquences L-R-G-B ou R-G-B-IR-CH4 avec changements de filtre, compensation de mise au point par filtre, pauses et nommage horodaté UTC unifié).
- **Mosaïque Lunaire / Solaire** :
  - Planificateur de grille de tuiles avec taux de recouvrement configurable, guidage visuel et déplacement automatisé de la monture entre panneaux, suivi du statut d'acquisition de chaque tuile.

---

## 5. Exigences de Conformité Architecture, Performance & Dépôt

Toute implémentation des Lots 1 à 4 doit respecter strictement les règles définies dans `AGENTS.md` et `.agents/rules/` :

1. **Architecture Hexagonale & DDD Stricte** :
   - **`CassiniFlow.Domain`** : zéro dépendance vers Avalonia, OpenCV, FFmpeg, les pilotes matériels ou le système de fichiers. Modèles immuables / value objects, ports entrants (`ILiveStackingUseCase`, etc.), ports sortants (`ICameraDriver`, `ISerRecorderFactory`, etc.) et services purs.
   - **`CassiniFlow.Application`** : référence **uniquement** `CassiniFlow.Domain`. Orchestre les cas d'utilisation (`LiveStackingSessionUseCase`) via les ports sortants sans importer d'adaptateurs concrets d'Infrastructure.
   - **`CassiniFlow.Infrastructure`** : implémente les ports sortants (codecs SER, `.CameraSettings.txt`, OpenCV, pilotes caméras/matériel), câblés par injection de dépendances dans `CassiniFlow.Desktop/App.axaml.cs`.
   - **`CassiniFlow.Desktop` & `CassiniFlow.Cli`** : adaptateurs primaires (MVVM Avalonia 12.1.5 / CLI).
2. **Design Patterns** :
   - *Strategy* (stratégies Focus Assistant, Auto-WB, débayérisation, qualité), *Factory* (`ISerRecorderFactory`, `IMediaReaderFactory`), *Pipeline* (étapes composables), *Adapter* (caméras, OpenCV, matériel Alpaca/SDK), *Observer* (événements télémétrie & affichage).
3. **Hot Paths Zero-Allocation (.NET 10 / C# 14)** :
   - `<Nullable>enable</Nullable>` et `<AllowUnsafeBlocks>true</AllowUnsafeBlocks>`.
   - Aucune allocation de tableaux par frame dans les boucles critiques : utilisation systématique de `Span<T>`, `ReadOnlySpan<T>`, `ArrayPool<T>.Shared`, buffers réutilisables et pointeurs `unsafe` lorsque pertinent.
   - Coalescence des mises à jour UI (`Interlocked.Exchange` + `DispatcherPriority.Background`) pour éviter toute saturation du thread graphique Avalonia.
4. **Avalonia 12.1.5, NightVision-Safe & Bilinguisme FR/EN** :
   - Tous les contrôles custom doivent respecter les 3 thèmes (`DeepSpaceDark`, `CleanLabLight`, `NightVision`) via `ThemeService.NightVisionVariant` et les clés `App.axaml` / `cassiniflow-theme-palette.json` (aucun fond clair ni accent bleu/cyan résiduel en mode NightVision).
   - 100 % des libellés visibles passent par `{loc:Tr ...}` / `Loc.Get(...)` avec parité stricte entre `fr.json` et `en.json`.
5. **Workflow Git & Hygiène du Dépôt** :
   - Commits locaux au format *Conventional Commits*.
   - Interdiction absolue de versionner `.stitch/`, `.ser`, `.fit`, `.fits`, `publish/`, `cassiniflow_output/`, ou de pousser/fusionner sans autorisation explicite.
