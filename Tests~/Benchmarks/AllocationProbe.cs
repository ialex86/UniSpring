using System;
using System.IO;
using System.Threading;
using Unity.Profiling;
using Unity.Jobs;
using UnityEngine;

namespace UniSpringBench
{
    // A capability probe, not a benchmark. Never assume a valid recorder actually records GC.Alloc.
    public static class AllocationProbe
    {
        [Serializable]
        private sealed class Result
        {
            public string unity;
            public bool frameValid;
            public bool allocValid;
            public int frameBefore;
            public int frameAfter;
            public long frameCurrentBefore;
            public long frameCurrentAfter;
            public int allocBefore;
            public int allocAfter;
            public long allocBytes;
            public int workerAllocBefore;
            public int workerAllocAfter;
            public long workerAllocBytes;
            public bool workerFrameValid;
            public long workerFrameDelta;
            public long allThreadsWorkerDelta;
            public long jobScheduleBytes;
            public int jobScheduleEvents;
            public long jobCompleteBytes;
            public int jobCompleteEvents;
        }

        public static void Run()
        {
            var result = new Result { unity = Application.unityVersion };
            var options = ProfilerRecorderOptions.StartImmediately |
                          ProfilerRecorderOptions.WrapAroundWhenCapacityReached |
                          ProfilerRecorderOptions.CollectOnlyOnCurrentThread;
            using (var frame = new ProfilerRecorder(ProfilerCategory.Memory, "GC Allocated In Frame", 128, options))
            using (var alloc = new ProfilerRecorder(ProfilerCategory.Memory, "GC.Alloc", 128, options))
            {
                result.frameValid = frame.Valid;
                result.allocValid = alloc.Valid;
                result.frameBefore = frame.Count;
                result.frameCurrentBefore = frame.CurrentValue;
                result.allocBefore = alloc.Count;
                Allocate();
                result.frameAfter = frame.Count;
                result.frameCurrentAfter = frame.CurrentValue;
                result.allocAfter = alloc.Count;
                for (var index = 0; index < alloc.Count; index++)
                    result.allocBytes += alloc.GetSample(index).Value;
            }
            using var global = new ProfilerRecorder(ProfilerCategory.Memory, "GC Allocated In Frame", 128,
                ProfilerRecorderOptions.StartImmediately | ProfilerRecorderOptions.SumAllSamplesInFrame);
            var globalBefore = global.CurrentValue;
            var worker = new Thread(() =>
            {
                using (var frame = new ProfilerRecorder(ProfilerCategory.Memory, "GC Allocated In Frame", 128, options))
                using (var alloc = new ProfilerRecorder(ProfilerCategory.Memory, "GC.Alloc", 128, options))
                {
                    result.workerFrameValid = frame.Valid;
                    var before = frame.CurrentValue;
                    result.workerAllocBefore = alloc.Count;
                    Allocate();
                    result.workerFrameDelta = frame.CurrentValue - before;
                    result.workerAllocAfter = alloc.Count;
                    for (var index = 0; index < alloc.Count; index++)
                        result.workerAllocBytes += alloc.GetSample(index).Value;
                }
            });
            worker.Start();
            worker.Join();
            result.allThreadsWorkerDelta = global.CurrentValue - globalBefore;
            using (var frame = new ProfilerRecorder(ProfilerCategory.Memory, "GC Allocated In Frame", 128, options))
            using (var alloc = new ProfilerRecorder(ProfilerCategory.Memory, "GC.Alloc", 4096,
                       options | ProfilerRecorderOptions.WrapAroundWhenCapacityReached))
            {
                var handles = new JobHandle[1000];
                var before = frame.CurrentValue;
                var events = alloc.Count;
                for (var index = 0; index < handles.Length; index++) handles[index] = new EmptyJob().Schedule();
                result.jobScheduleBytes = frame.CurrentValue - before;
                result.jobScheduleEvents = alloc.Count - events;
                JobHandle.ScheduleBatchedJobs();
                before = frame.CurrentValue;
                events = alloc.Count;
                for (var index = 0; index < handles.Length; index++) handles[index].Complete();
                result.jobCompleteBytes = frame.CurrentValue - before;
                result.jobCompleteEvents = alloc.Count - events;
            }
            var json = JsonUtility.ToJson(result, true);
            File.WriteAllText(Environment.GetEnvironmentVariable("UNISPRING_BENCH_OUTPUT"), json);
            UnityEngine.Debug.Log("UNISPRING_ALLOCATION_PROBE " + json);
        }

        private struct EmptyJob : IJob { public void Execute() { } }

        private static void Allocate()
        {
            var data = new byte[65536];
            GC.KeepAlive(data);
        }
    }
}
