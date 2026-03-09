> **Draft Status**  
> This repository provides a first version implementation of the proposed XR data pipeline. More supporting examples will be added for camera ready submission.

## Introduction

This Unity Plugin `LayerAwareLogging` operationalizes the proposed XR data pipeline taxonomy for the Meta Quest HMD devices (specifically the Quest Pro which allows eye, face, and body tracking).

## Data Flow (Quest-Focused Example)

For the Quest Pro, behavioral tracking data propagates through the pipeline shown in the following figure. 
(to add figure here)

## Setup (Unity Project)

1. Create a new Unity Project (Select the Universal 3D template)
2. Inside your project, go to Window -> Package Manager -> Add Package from git URL -> Paste this repo's GitHub link
3. After installation, import the plugin samples from the Samples tab
4. Go to Assets -> Samples -> Layer Aware Logging -> 1.0.0 -> Tracking Sample Scene -> Scenes
5. Open TrackingSceneLayer2 (before post-processing and retargeting) or TrackingSceneLayer3 (after post-processing and retargeting)
6. Connect the Meta Quest Pro 
7. Go to Build Settings -> Build and Run 
8. Once the app starts, data gets logged automatically to CSV files located in the application data folder.

In your project settings, make sure to enable the Eye Gaze Profile and accept the automatic fixes proposed by the Meta SDK.

## Offline Replay (for Layer 3 - after retargeting)
1. Go to Assets -> Samples -> Layer Aware Logging -> 1.0.0 -> Tracking Sample Scene -> Scenes
2. Open ReplayScene
3. On the RealisticCharacter, set the CSV Text properties in the different pose providers to your CSV files.
4. When starting the application, the logged data will be played back on the avatar.
