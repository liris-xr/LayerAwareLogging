
## Introduction

This Unity Plugin `LayerAwareLogging` operationalizes the proposed XR data pipeline taxonomy for the Meta Quest HMD devices (specifically the Quest Pro which allows eye, face, and body tracking).

## Data Flow (Quest-Focused Example)

For the Quest Pro, behavrioal tracking data propagates through the pipeline shown in the following figure. 


## Setup (Unity Project)

1. Create a new Unity Project (Select the Universal 3D template)
2. Inside your project, go to Window -> Package Manager -> Add Package from git URL -> Paste this repo's GitHub link
3. In Assets -> Samples -> Open TrackingSceneLayer2 or Layer 3
4. Connect the Meta Quest Pro 
5. Go to Build Settings -> Build and Run 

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

