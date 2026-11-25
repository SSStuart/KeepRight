using Rage;
using Rage.Native;
using System;
using System.Linq;
using System.Reflection;
using System.Windows.Forms;

[assembly: Rage.Attributes.Plugin("KeepRight", Description = "Make the vehicles driving in front of you in the left lane on the highway change lanes", Author = "SSStuart", PrefersSingleInstance = true, SupportUrl = "https://ssstuart.net/discord")]

namespace KeepRight
{
    public static class EntryPoint
    {
        public static string pluginName = "KeepRight";
        public static string pluginVersion = Assembly.GetExecutingAssembly().GetName().Version.ToString();
        public static Localization l10n = new Localization();

        private static bool isKeyButtonDefined = false;
        private static int checkDelayMs = 2000;
        private static int hornWeight = 0;
        private static int lastHornWeight = 0;

        public static void Main()
        {
            Game.LogTrivial($"{pluginName} plugin v{pluginVersion} has been loaded.");

            UpdateChecker.CheckForUpdates();

            Settings.LoadSettings();

            isKeyButtonDefined = Settings.CHECK_KEY != Keys.None || Settings.CHECK_CONT_BUTTON != ControllerButtons.None;

            float checkFrequency = !isKeyButtonDefined ? Settings.CHECK_FREQUENCY : 2;
            checkDelayMs = (int)(1 / checkFrequency) * 1000;

            if (isKeyButtonDefined)
            {
                GameFiber.StartNew(delegate
                {
                    while (true)
                    {
                        if (((Settings.CHECK_KEY != Keys.None && Game.IsKeyDown(Settings.CHECK_KEY)) || (Settings.CHECK_CONT_BUTTON != ControllerButtons.None && Game.IsControllerButtonDown(Settings.CHECK_CONT_BUTTON))) 
                            && Game.LocalPlayer.Character.Exists() && Game.LocalPlayer.Character.IsInAnyVehicle(false) && Game.LocalPlayer.Character.CurrentVehicle.Speed > 2)
                            CheckForVehicles();
                        GameFiber.Yield();
                    }
                });
            }
            else
            {
                if (Settings.CHECK_FREQUENCY == 0 || Settings.CHECK_FREQUENCY > 100)
                {
                    Game.LogTrivial("Plugin stopped! Check frequency is " + (Settings.CHECK_FREQUENCY == 0 ? "too low" : "too high"));
                    return;
                }

                GameFiber.StartNew(delegate
                {
                    while (true)
                    {
                        if (Game.LocalPlayer.Character.Exists() && Game.LocalPlayer.Character.IsInAnyVehicle(false) && Game.LocalPlayer.Character.CurrentVehicle.Speed > 2)
                        {
                            CheckForVehicles();
                        }
                        lastHornWeight = hornWeight;
                        hornWeight = 0;
                        GameFiber.Wait(checkDelayMs);
                    }
                });

                GameFiber.StartNew(delegate
                {
                    while (true)
                    {
                        if (Game.LocalPlayer.Character.IsInAnyVehicle(false) && Game.LocalPlayer.IsPressingHorn)
                            hornWeight++;
                        GameFiber.Wait(100);
                    }
                });
            }
        }

        private static void CheckForVehicles()
        {
            Vehicle[] drivingVehiclesInFront = World.GetEntities(GetEntitiesFlags.ConsiderGroundVehicles | GetEntitiesFlags.ExcludeEmptyVehicles | GetEntitiesFlags.ExcludePlayerVehicle | (Settings.ENABLE_FOR_OTHER_EMERGENCY_VEHICLES ? 0 : GetEntitiesFlags.ExcludeEmergencyVehicles)).Cast<Vehicle>().ToArray();
            drivingVehiclesInFront = drivingVehiclesInFront.Where((vehicle) => DoesVehicleMeetCriteria(vehicle)).ToArray();

            foreach (Vehicle vehicle in drivingVehiclesInFront)
            {
                if (!vehicle.Exists() || !vehicle.HasDriver)
                    continue;

                Vector3 nodeCheckPos = vehicle.GetOffsetPositionFront(10);

                NativeFunction.Natives.GET_CLOSEST_VEHICLE_NODE_WITH_HEADING(
                    nodeCheckPos.X, nodeCheckPos.Y, nodeCheckPos.Z,
                    out Vector3 nodePos, out float nodeHeading, 0, 3.0f, 0f);

                vehicle.Metadata.KR_isGoingRight = true;

                GameFiber.StartNew(delegate
                {
                    // Random delay to avoid triggering the lane change at a fixed frequency
                    GameFiber.Sleep(MathHelper.GetRandomInteger(0, checkDelayMs));
                    if (!DoesVehicleMeetCriteria(vehicle))
                        return;

                    NativeFunction.Natives.GET_CLOSEST_VEHICLE_NODE_WITH_HEADING(
                       nodeCheckPos.X, nodeCheckPos.Y, nodeCheckPos.Z,
                       out nodePos, out float _, 0, 3.0f, 0f);
                    NativeFunction.Natives.GET_ROAD_BOUNDARY_USING_HEADING(
                        nodeCheckPos.X, nodeCheckPos.Y, nodeCheckPos.Z,
                        vehicle.Heading, out Vector3 roadBoundPos);
                    NativeFunction.Natives.GET_VEHICLE_NODE_PROPERTIES(
                        nodePos.X, nodePos.Y, nodePos.Z,
                        out int _, out int flags);

                    bool isInJunction = (flags & (1 << 7)) != 0;
                    if (isInJunction)
                    {
                        vehicle.Metadata.KR_timeout = Game.GameTime + 5000;
                        return;
                    }
                    bool isOnHighway = (flags & (1 << 6)) != 0;
                    bool isOnLeftSideOfRoad = vehicle.GetPositionOffset(nodePos).X > 0;
                    bool doesLaneToRightExist = vehicle.GetPositionOffset(roadBoundPos).X > 5;

                    bool isRightLaneOccupied = World.TraceBox(vehicle.GetOffsetPosition(new Vector3(4, 0, 0)), vehicle.Orientation, new Vector3(2, vehicle.Length + vehicle.Speed, 3), TraceFlags.IntersectVehicles, vehicle).Hit;
                    if (isRightLaneOccupied && Settings.ACCELERATE_IF_CANT_CHANGE_LANES)
                    {
                        vehicle.Metadata.KR_timeout = Game.GameTime + 5000;
                        vehicle.Driver.Tasks.PerformDrivingManeuver(VehicleManeuver.GoForwardStraightHalfAcceleration).WaitForCompletion(100); // Seems needed for CruiseWithVehicle to take effect
                        vehicle.Driver.Tasks.CruiseWithVehicle(vehicle.Speed + 3f).WaitForCompletion(5000);
                        vehicle.Driver.Tasks.Clear();
                    }

                    bool isPlayerSirenOn = Game.LocalPlayer.Character.CurrentVehicle.IsSirenOn;

                    float mergeChance = (60 - vehicle.DistanceTo2D(Game.LocalPlayer.Character.Position)
                        + (!isOnHighway ? Settings.WEIGHT_NOT_HIGHWAY : 0)
                        + (lastHornWeight * Settings.WEIGHT_HORN)
                        + (vehicle.IsBig ? Settings.WEIGHT_BIG_VEHICLES : 0)
                        + (Game.LocalPlayer.Character.CurrentVehicle.Model.IsEmergencyVehicle ? Settings.WEIGHT_PLAYER_IN_EMERGENCY_VEHICLE : 0)
                        + (isPlayerSirenOn ? 50 : 0)
                        + (isKeyButtonDefined ? Settings.WEIGHT_KEY : 0)) / 100;

                    if ((!isPlayerSirenOn || (Settings.ENABLE_BIG_VEHICLE_SIREN_ON && vehicle.IsBig)) && (isOnLeftSideOfRoad || doesLaneToRightExist) && !isRightLaneOccupied && MathHelper.GetRandomSingle(0, 1) < mergeChance)
                    {
                        float taskSpeed = Math.Max(vehicle.Speed, 5);
                        Vector3 targetRoadPosition = vehicle.GetOffsetPosition(new Vector3(isOnHighway ? 5 : 4, 5 + 3 * taskSpeed, 0));
                        Vector3 turnCheckPosition = vehicle.GetOffsetPositionFront(20);
                        NativeFunction.Natives.GET_CLOSEST_VEHICLE_NODE_WITH_HEADING(
                           turnCheckPosition.X, turnCheckPosition.Y, turnCheckPosition.Z,
                           out Vector3 targetNodePos, out float turnCheckHeading, 0, 3.0f, 0f);
                        if (Math.Abs(vehicle.Heading - turnCheckHeading) > 20)
                            return;

                        float targetXOffset = vehicle.GetPositionOffset(targetNodePos).X - vehicle.GetPositionOffset(nodePos).X;
                        targetRoadPosition.X -= MathHelper.Clamp(targetXOffset, -4, 4);

                        bool isTargetOnRoad = false;
                        int retryNb = 0;
                        do
                        {
                            targetRoadPosition = vehicle.GetOffsetPosition(new Vector3(isOnHighway ? 5 : 4, (3 - retryNb) * taskSpeed, 0));
                            isTargetOnRoad = NativeFunction.Natives.IS_POINT_ON_ROAD<bool>(targetRoadPosition.X, targetRoadPosition.Y, targetRoadPosition.Z, vehicle);
                            retryNb++;
                        }
                        while (!isTargetOnRoad && retryNb < 3);
                        if (!isTargetOnRoad)
                            return;

                        NativeFunction.Natives.GET_VEHICLE_NODE_PROPERTIES(
                            targetRoadPosition.X, targetRoadPosition.Y, targetRoadPosition.Z,
                            out int _, out flags);

                        isInJunction = (flags & (1 << 7)) != 0;
                        if (isInJunction)
                        {
                            vehicle.Metadata.KR_timeout = Game.GameTime + 5000;
                            return;
                        }

                        Game.LogTrivial($"Starting lane change for {vehicle.Model.Name}. Current heading: {vehicle.Heading} - Speed: {vehicle.Speed} - Target: {targetRoadPosition}");
                        Blip mergingVehicleBlip = null;
                        GameFiber drawLine = null;
                        if (Settings.DEBUG)
                        {
                            Game.DisplayNotification($"Starting merge for {vehicle.Model.Name}");
                            mergingVehicleBlip = new Blip(vehicle)
                            {
                                Sprite = BlipSprite.CarWash,
                                Alpha = 0.5f
                            };
                            drawLine = GameFiber.StartNew(delegate
                            {
                                uint endTime = Game.GameTime + 5000;
                                while (Game.GameTime < endTime && vehicle.Exists())
                                {
                                    NativeFunction.Natives.DRAW_LINE(targetRoadPosition.X, targetRoadPosition.Y, targetRoadPosition.Z + 0.5f, vehicle.Position.X, vehicle.Position.Y, vehicle.Position.Z, 50, 50, 255, 200);
                                    GameFiber.Yield();
                                }
                            });
                        }

                        vehicle.Driver.Tasks.DriveToPosition(targetRoadPosition, taskSpeed, VehicleDrivingFlags.DriveAroundObjects | VehicleDrivingFlags.DriveAroundPeds | VehicleDrivingFlags.DriveAroundVehicles | VehicleDrivingFlags.IgnorePathFinding | VehicleDrivingFlags.FollowTraffic | VehicleDrivingFlags.RespectIntersections, 3);
                        uint taskTimeout = Game.GameTime + 10000;
                        UseTurnSignalForSeconds(vehicle, 10);
                        while (Vector3.DistanceSquared(vehicle.Position, targetRoadPosition) > 10 * 10)
                        {
                            GameFiber.Sleep(100);
                        }
                        if (vehicle.Exists())
                        {
                            if (vehicle.HasDriver)
                                vehicle.Driver.Tasks.Clear();
                            if (Settings.DEBUG && mergingVehicleBlip.Exists())
                                mergingVehicleBlip.Delete();
                            if (Settings.DEBUG && drawLine != null)
                                drawLine.Abort();
                        }
                        UseTurnSignalForSeconds(vehicle, 2 + MathHelper.GetRandomInteger(3));
                    } else if ((!isPlayerSirenOn || (Settings.ENABLE_BIG_VEHICLE_SIREN_ON && vehicle.IsBig)) && (isOnLeftSideOfRoad || doesLaneToRightExist) && isRightLaneOccupied)
                    {
                        UseTurnSignalForSeconds(vehicle, 2 + MathHelper.GetRandomInteger(2));
                    }
                });

                if (vehicle.Exists())
                    vehicle.Metadata.KR_isGoingRight = false;

                GameFiber.Yield();
            }
        }

        private static bool DoesVehicleMeetCriteria(Vehicle vehicle)
        {
            bool isVehicleValid = vehicle.Exists() && vehicle.HasDriver;
            bool isVehicleAlreadyChangingOrTimedOut = vehicle.Metadata.KR_isGoingRight ?? false || (vehicle.Metadata.KR_timeout ?? Game.GameTime - 1000) > Game.GameTime;
            bool isVehicleInFrontOfPlayer = Vector3.DistanceSquared(vehicle.Position, Game.LocalPlayer.Character.GetOffsetPositionFront(40)) < 40 * 40;
            bool isDriverTaskFree = vehicle.HasDriver && vehicle.Driver.Tasks.CurrentTaskStatus == TaskStatus.NoTask;
            bool isVehicleDrivingFastEnough = vehicle.Speed > 3 && vehicle.Speed <= Game.LocalPlayer.Character.Speed + 4;
            bool isVehicleHeadingSimilarToPlayer = Math.Abs(vehicle.Heading - Game.LocalPlayer.Character.Heading) < 40;
            bool isPlayerJustBehindVehicle = vehicle.GetPositionOffset(Game.LocalPlayer.Character.Position).X < 3 && vehicle.GetPositionOffset(Game.LocalPlayer.Character.Position).X > -5;

            return isVehicleValid && !isVehicleAlreadyChangingOrTimedOut && isVehicleInFrontOfPlayer && isDriverTaskFree && isVehicleDrivingFastEnough && isVehicleHeadingSimilarToPlayer && isPlayerJustBehindVehicle && !vehicle.IsSirenOn;
        }

        private static void UseTurnSignalForSeconds(Vehicle vehicle, int seconds)
        {
            GameFiber.StartNew(delegate
            {
                uint turnSignalTimeout = Game.GameTime + (uint)seconds * 1000;
                while (Game.GameTime < turnSignalTimeout && vehicle.Exists())
                {
                    vehicle.IndicatorLightsStatus = VehicleIndicatorLightsStatus.RightOnly;
                    GameFiber.Yield();
                }
            });
        }
        private static void OnUnload(bool variable)
        {
            Game.LogTrivial("Unloading...");

            Game.LogTrivial("Unloaded");
        }
    }
}
