using DV.RemoteControls;
using System.Collections.Specialized;
using System.Globalization;
using UnityEngine;

namespace DvMod.RemoteDispatch
{
    public static class LocoControl
    {
        public static bool CanBeControlled(TrainCar trainCar)
        {
            return trainCar.GetComponent<RemoteControllerModule>() != null;
        }
        
        public static RemoteControllerModule? GetLocoController(string guid)
        {
            return TrainCarRegistry.Instance
                .GetTrainCarByCarGuid(guid)
                ?.GetComponent<RemoteControllerModule>();
        }

        public static bool RunCommand(RemoteControllerModule controller, NameValueCollection queryString)
        {
            if (queryString.Count == 0)
                return false;

            var commands = new (string? key, float value, int coupler)[queryString.Count];
            for (var i = 0; i < commands.Length; i++)
            {
                var key = queryString.GetKey(i);
                var text = queryString.Get(i);
                if (key == "uncouple")
                {
                    if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var coupler)
                        || coupler == 0 || coupler > controller.GetNumberOfCarsInFront()
                        || coupler < -controller.GetNumberOfCarsInRear())
                        return false;
                    commands[i] = (key, 0f, coupler);
                    continue;
                }
                if (key != "trainBrake" && key != "independentBrake" && key != "reverser"
                    && key != "throttle" && key != "couple")
                    return false;
                if (!float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
                    || float.IsNaN(value) || float.IsInfinity(value))
                    return false;
                commands[i] = (key, Mathf.Clamp01(value), 0);
            }

            foreach (var (key, value, coupler) in commands)
            {
                switch (key)
                {
                case "trainBrake":
                    controller.controlsOverrider.Brake?.Set(value);
                    break;
                case "independentBrake":
                    controller.controlsOverrider.IndependentBrake?.Set(value);
                    break;
                case "reverser":
                    controller.controlsOverrider.Reverser?.Set(value);
                    break;
                case "throttle":
                    controller.controlsOverrider.Throttle?.Set(value);
                    break;
                case "couple":
                    controller.RemoteControllerCouple();
                    break;
                case "uncouple":
                    controller.Uncouple(coupler);
                    break;
                }
            }
            return true;
        }
    }
}
