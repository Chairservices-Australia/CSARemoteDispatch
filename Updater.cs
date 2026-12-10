using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace DvMod.RemoteDispatch
{
    public class Updater : MonoBehaviour
    {
        private static int mainThreadId;
        private static Updater? instance;
        private static readonly object instanceLock = new object();
        private readonly ConcurrentQueue<(Action Run, Action Cancel)> taskQueue =
            new ConcurrentQueue<(Action, Action)>();

        private void Awake()
        {
            lock (instanceLock)
            {
                mainThreadId = Thread.CurrentThread.ManagedThreadId;
                instance = this;
            }
        }

        public void Start()
        {
            StartCoroutine(CheckPlayerTransformCoro());
            StartCoroutine(CheckTrainsetsCoro());
            StartCoroutine(DeferredEventsCoro());
            StartCoroutine(Routing.RetryPendingCoroutine());
            StartCoroutine(SpeedSigns.DiscoveryCoroutine());
            StartCoroutine(AiTrainsCoro());
            StartCoroutine(AiDriversCoro());
            SceneManager.sceneLoaded += OnSceneLoaded;
            SceneManager.sceneUnloaded += OnSceneUnloaded;
            for (var i = 0; i < SceneManager.sceneCount; i++)
                SpeedSigns.QueueScene(SceneManager.GetSceneAt(i));
        }

        private static void OnSceneLoaded(Scene scene, LoadSceneMode mode) =>
            SpeedSigns.QueueScene(scene);

        private static void OnSceneUnloaded(Scene scene) =>
            SpeedSigns.ForgetScene(scene);

        private void OnDestroy()
        {
            StopAcceptingWork();
            SceneManager.sceneLoaded -= OnSceneLoaded;
            SceneManager.sceneUnloaded -= OnSceneUnloaded;
        }

        private static GameObject? rootObject;

        public static void Create()
        {
            if (rootObject == null)
            {
                rootObject = new GameObject();
                GameObject.DontDestroyOnLoad(rootObject);
                rootObject.AddComponent<Updater>();
            }
        }

        public static void Destroy()
        {
            if (instance != null)
            {
                instance.StopAllCoroutines();
                instance.StopAcceptingWork();
            }
            if (rootObject != null)
            {
                GameObject.Destroy(rootObject);
                rootObject = null;
            }
        }

        private void StopAcceptingWork()
        {
            lock (instanceLock)
            {
                if (ReferenceEquals(instance, this))
                    instance = null;
            }
            while (taskQueue.TryDequeue(out var work))
                work.Cancel();
        }

        /// Run work that has to happen on the game thread but is too big for one
        /// frame, letting it yield between slices. Must be called from the game
        /// thread. Returns false when there is nothing to run it on - before the
        /// mod has finished starting, or after it has been shut down.
        public static bool RunSliced(IEnumerator routine)
        {
            if (instance == null)
                return false;
            instance.StartCoroutine(routine);
            return true;
        }

        private IEnumerator CheckPlayerTransformCoro()
        {
            var wait = WaitFor.Seconds(0.1f);
            while (true)
            {
                yield return wait;
                PlayerData.CheckTransform();
            }
        }

        private IEnumerator CheckTrainsetsCoro()
        {
            var wait = WaitFor.Seconds(0.1f);
            while (true)
            {
                foreach (var trainset in Trainset.allSets)
                {
                    if (!trainset.firstCar.isStationary)
                    {
                        CarUpdater.MarkTrainsetAsDirty(trainset);
                    }
                }
                // The web UI renders at 10 Hz. Scanning every game frame only
                // repeats the same work and increases contention with the
                // multiplayer update loop without producing a visible update.
                yield return wait;
            }
        }

        /// Ambient passenger workings: retire the finished, top up the roster.
        ///
        /// Slow on purpose. Nothing here is urgent - a working runs for minutes
        /// - and the route table it reads is itself only advanced once a
        /// second, so a faster pass would only re-read the same answer.
        private IEnumerator AiTrainsCoro()
        {
            var wait = WaitFor.Seconds(5f);
            while (true)
            {
                yield return wait;
                AiTrains.Supervise();
            }
        }

        /// The regulator and brake on every ambient working.
        ///
        /// Four times a second. Faster buys nothing - a train takes hundreds of
        /// metres to answer a control - and the signal reading this does per
        /// train is a walk along the road ahead, which is the one genuinely
        /// expensive thing these cost.
        private IEnumerator AiDriversCoro()
        {
            var wait = WaitFor.Seconds(0.25f);
            while (true)
            {
                yield return wait;
                AiDrivers.Tick();
            }
        }

        private IEnumerator DeferredEventsCoro()
        {
            while (true)
            {
                // A burst of HTTP/network work must not monopolize a frame.
                // Remaining actions stay queued for the next frame.
                var remaining = 64;
                while (remaining-- > 0 && taskQueue.TryDequeue(out var work))
                    work.Run();
                yield return null;
            }
        }

        public static Task RunOnMainThread(Action action) => RunOnMainThread(() =>
        {
            action();
            return true;
        });

        public static Task<T> RunOnMainThread<T>(Func<T> func)
        {
            lock (instanceLock)
            {
                if (ReferenceEquals(instance, null))
                    return Task.FromException<T>(new OperationCanceledException("The dispatch world is unavailable."));
                if (Thread.CurrentThread.ManagedThreadId != mainThreadId)
                {
                    var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
                    instance!.taskQueue.Enqueue((
                        () =>
                        {
                            try
                            {
                                tcs.SetResult(func());
                            }
                            catch (Exception e)
                            {
                                tcs.SetException(e);
                            }
                        },
                        () => tcs.SetCanceled()));
                    return tcs.Task;
                }
            }
            try
            {
                return Task.FromResult(func());
            }
            catch (Exception e)
            {
                return Task.FromException<T>(e);
            }
        }
    }
}
