# Layer Aware Logging

![5 Layer stages](Documentation~/figure1_wide.png)<br />

## Introduction

This Unity Plugin `LayerAwareLogging` operationalizes the proposed XR data pipeline taxonomy for the Meta Quest HMD devices (specifically the Quest Pro which allows eye, face, and body tracking).

## Data Flow (Quest-Focused Example)

For the Quest Pro, behavioral tracking data propagates through the pipeline shown in the following figure (excluding layer 4).<br/>

![Data flow diagram excluding layer 4](Documentation~/diagram.png)
Because sensor-level measurements (Layer 0) and direct runtime logging (Layer 1) are inaccessible on Meta Quest Pro and Meta Quest devices in general, our plugin logs at downstream stages where software-level processing can affect data fidelity and timing.

At the engine/framework level (Layer 2), the plugin logs all tracking outputs accessed through API calls (exposed through Meta's `OVRPlugin` script in the Core SDK), capturing the earliest application-visible representation of each modality.

At the application level (Layer 3), logging is more nuanced and depends on the SDKs and custom logic added by the researcher or developer. The first logging point is where signals are exposed through the XR Core SDK's OVR classes (for example, `OVREyeGaze`, `OVRBody`, and `OVRFaceExpressions`). For body and face tracking, which undergo additional processing, data can also be logged after retargeting to the application's avatar rig and conversion to bone transforms or blendshapes. This is where our plugin logs face and body motion at Layer 3.

## Install

### (Option A) From Git

1. Create a new Unity Project (e.g. universal 3D template).
2. Inside your project, go to `Window -> Package Manager -> Add Package from git URL`.
3. Paste this repository's URL and click `Add`.

### (Option B) From Disk

1. Download the repository as a ZIP file and extract it on your disk.
2. Create a new Unity Project (e.g. universal 3D template).
3. Inside your project, go to `Window -> Package Manager -> Add Package from disk`.
4. Select the `package.json` located in the package directory and click `Open`.

### Configuration

In your project, accept the available fixes from the `Project Setup Tool`.<br />
![project validation](Documentation~/project_validation1.png)<br />
![project validation](Documentation~/project_validation2.png)
<br />
In `Project Settings > XR Plug-in Management > OpenXR`, enable the following profiles:<br />
![configuration of the project](Documentation~/screenshot_config.png)<br />

## Usage

We provide two sample scenes: one for logging and one for replay. To import the samples:
1. Go to `Window -> Package Manager`.
2. Select `Layer Aware Logging`.
3. Go to `Samples`.
4. Import the `Tracking Sample Scene`.
5. The scenes will get imported in `Assets/Samples/Layer Aware Logging/1.0.0/Tracking Sample Scene/Scenes`.

### Data Logging

1. Open the `TrackingScene`.
2. In the Scene Hierarchy, select `CameraRig`. In the `OVR Manager component`, under `Quest Features`, set  Body, Face, and Eye Tracking Support to Required. 
3. Connect the Meta Quest Pro.
4. Go to Build Settings -> Build and Run. 
5. Once the app starts, data gets logged automatically from Layer 2 and Layer 3 to CSV files located in the application data folder. Ensure to close the application for the data logging to finish properly.



### Offline Replay

The offline replay allows you to replay the data logged in the tracking scene on an avatar, including body pose, eye gaze and face expressions. You may import your own avatar.<br />

![offline replay](Documentation~/offline_replay.png)<br />

An example of replay is provided in the `ReplayScene` in the samples of the package:

1. Go to `Assets -> Samples -> Layer Aware Logging -> 1.0.0 -> Tracking Sample Scene -> Scenes`.
2. Open `ReplayScene`.
3. On the `RealisticCharacter`, set the `CSV Text` properties in the different pose providers (i.e. CSVBodyPoseProvider, CSVEyePoseProvider, CSVFaceExprProvider) to your CSV files.
4. When starting the application, the logged data will be played back on the avatar.

## Citation

ANONYMIZED