
## Introduction

This Unity Plugin `LayerAwareLogging` operationalizes the proposed XR data pipeline taxonomy for the Meta Quest HMD devices (specifically the Quest Pro which allows eye, face, and body tracking).

## XR Data Pipeline in This Plugin

For the Quest Pro, behavrioal tracking data propagates through the pipeline shown in the following figure. 

### Data Flow (Quest-Focused Example)


## Setup (Unity Project)

1. Open your Unity project (or create a new one).
2. Ensure your project has the required XR packages:
	 - XR Plug-in Management 
	 - OpenXR Plugin (or your target runtime)
	 - Meta/Quest SDK packages: 
        - Meta XR Core SDK (from unity asset store)
        - Meta XR Interaction SDK (from unity asset store)
        - Meta Movement SDK (using this link) 
            - install body tracking sample 
3. Window -> Package Manager -> Add Package from git URL

## How to Attach Scripts

1. Open the Movement Sample Scene "/Assets/Samples/Meta XR Movement SDK/'sdk_version'/Body Tracking Samples/Body/Scenes/MovementBody.unity"
2. Remove the StylizedCharacter from both Objects and Mirrored Objects
3. Attach the needed logging script (or all) on the ReaisticCharacter avatar under Objects
4. In Build Settings -> Scenes in Build -> add this movement sample scene 
5. Build and run your application on the meta quest or meta quest pro (for additional eye and face tracking)

## Offline Replay
1. locate your CSV files in "user/AppData/LocalLow/'your_unity_app_name'"
2. Add the CSV to your asset folder
3. In another custom scene with your own avatar of choice: add the provider script, and attach the relevant CSV file for replay.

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

