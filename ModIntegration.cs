using DV.ThingTypes;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityModManagerNet;

namespace DvMod.RemoteDispatch
{
    /// What Custom Car Loader knows about the cars it has added.
    ///
    /// Reached by reflection, the way this mod reaches Passenger Jobs and
    /// Persistent Jobs: taking a compile-time reference would make CCL required
    /// to load at all, and every one of these questions has a sensible answer
    /// when it is absent.
    public static class CustomCars
    {
        private static bool looked;
        private static MethodInfo? getTrainsetForLivery;

        private static void Look()
        {
            if (looked)
                return;
            looked = true;
            try
            {
                var mod = UnityModManager.FindMod("DVCustomCarLoader");
                var manager = mod?.Assembly?.GetType("CCL.Importer.CarManager");
                getTrainsetForLivery = manager?.GetMethod("GetTrainsetForLivery",
                    BindingFlags.Public | BindingFlags.Static);
                Main.DebugLog(() => getTrainsetForLivery == null
                    ? "Custom Car Loader not found; custom cars unavailable"
                    : "Custom Car Loader found");
            }
            catch (Exception exception)
            {
                Main.DebugLog(() => "Custom Car Loader lookup failed: " + exception.Message);
            }
        }

        /// Every car in the set this livery belongs to - a loco and its tender,
        /// for the packs that ship one - or null when there is no such set.
        ///
        /// The order CCL returns is the order the pack authored, which is the
        /// order the cars couple in; the caller decides which end leads.
        public static List<TrainCarLivery>? TrainsetFor(TrainCarLivery livery)
        {
            Look();
            if (getTrainsetForLivery == null || livery == null)
                return null;
            try
            {
                var result = getTrainsetForLivery.Invoke(null, new object[] { livery });
                if (result is IEnumerable<TrainCarLivery> typed)
                    return typed.Where(item => item != null).ToList();
                if (result is IEnumerable loose)
                    return loose.OfType<TrainCarLivery>().ToList();
            }
            catch (Exception exception)
            {
                Main.DebugLog(() =>
                    $"Custom Car Loader trainset lookup failed for '{livery.id}': {exception.Message}");
            }
            return null;
        }
    }

    /// The coaches Passenger Jobs works with.
    ///
    /// Asked of that mod rather than listed here, because it already maintains
    /// the answer: its own jobs are built from this list, and it grows when
    /// somebody installs another coach pack.
    public static class PassengerCars
    {
        private static bool looked;
        private static MethodInfo? getAllPassengerCars;

        private static void Look()
        {
            if (looked)
                return;
            looked = true;
            try
            {
                var mod = UnityModManager.FindMod("PassengerJobs");
                var manager = mod?.Assembly?.GetType("PassengerJobs.Generation.ConsistManager");
                getAllPassengerCars = manager?.GetMethod("GetAllPassengerCars",
                    BindingFlags.Public | BindingFlags.Static);
                Main.DebugLog(() => getAllPassengerCars == null
                    ? "Passenger Jobs coach list not found; using the base game's coaches"
                    : "Passenger Jobs coach list found");
            }
            catch (Exception exception)
            {
                Main.DebugLog(() => "Passenger Jobs lookup failed: " + exception.Message);
            }
        }

        public static List<TrainCarLivery> All()
        {
            Look();
            if (getAllPassengerCars == null)
                return new List<TrainCarLivery>();
            try
            {
                var result = getAllPassengerCars.Invoke(null, null);
                if (result is IEnumerable<TrainCarLivery> typed)
                    return typed.Where(item => item != null).Distinct().ToList();
                if (result is IEnumerable loose)
                    return loose.OfType<TrainCarLivery>().Distinct().ToList();
            }
            catch (Exception exception)
            {
                Main.DebugLog(() => "Passenger Jobs coach list failed: " + exception.Message);
            }
            return new List<TrainCarLivery>();
        }
    }
}
