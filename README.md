
## Introduction

This Unity Plugin `LayerAwareLogging` operationalizes the proposed XR data pipeline taxonomy for the Meta Quest HMD devices (specifically the Quest Pro which allows eye, face, and body tracking).

## Data Flow (Quest-Focused Example)

For the Quest Pro, behavioral tracking data propagates through the pipeline shown in the following figure. 


## Setup (Unity Project)

1. Create a new Unity Project (Select the Universal 3D template)
2. Inside your project, go to Window -> Package Manager -> Add Package from git URL -> Paste this repo's GitHub link
3. After installation, import the plugin samples from the Samples tab
4. Go to Assets -> Samples -> Layer Aware Logging -> 1.0.0 -> Tracking Sample Scene -> Scenes
5. Open TrackingSceneLayer2 (before post-processing and retargeting) or TrackingSceneLayer3 (after post-processing and retargeting)
6. Connect the Meta Quest Pro 
7. Go to Build Settings -> Build and Run 

## Offline Replay (Only works for Layer 3 - after retargeting)
1. In Assets -> Samples -> Open ReplayScene
2. 

## Repository Structure (Quick Reference)

- `HmdPoseLayer2.cs`
- `ControllersPoseLayer2.cs`
- `SystemMetaData.cs`
- `EyeTracking/`
	- `CSVEyePoseProvider.cs`
	- `EyePoseLayer2.cs`
	- `EyePoseLayer3.cs`
- `FaceTracking/`
	- `CSVFaceExprProvider.cs`
	- `FaceExprLayer2.cs`
	- `FaceExprLayer3.cs`
- `BodyTracking/`
	- `CSVBodyPoseProvider.cs`
	- `BodyPoseLayer2.cs`
	- `BodyPoseLayer3.cs`

