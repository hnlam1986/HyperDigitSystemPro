using Mod03.Orchestrator.Contracts;
using Mod03.Orchestrator.Services;
using Xunit;

namespace Mod03.Orchestrator.Tests;

public sealed class WorkerConfigValidatorTests
{
    private static WorkerCapabilitiesDto SampleCapabilities() => new()
    {
        MaxCpuCores = 8,
        CpuAllowedList = [0, 1, 2, 3, 4, 5, 6, 7],
        RamTotalGb = 24.0,
        RamSafeLimitGb = 20.4,
        NvmeFreeGb = 350.0,
        RecommendedMaxProcesses = 4,
        CgroupV2Detected = true
    };

    [Fact]
    public void Validate_ValidConfigWithinHardwareBounds_ReturnsValid()
    {
        var cfg = new WorkerConfigDto
        {
            MaxProcesses = 4,
            CpuCoresAffinity = "0-7",
            QueuePrefetch = 8,
            ScheduleWindow = "07:00-23:00",
            AcceptNewJobs = true
        };

        var result = WorkerConfigValidator.Validate(cfg, SampleCapabilities());
        Assert.True(result.IsValid);
        Assert.Empty(result.Errors);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void Validate_ExceedsCpuOrDisallowedCoreOrRam_Returns422Errors()
    {
        var cfg = new WorkerConfigDto
        {
            MaxProcesses = 10,
            CpuCoresAffinity = "0-3,9",
            QueuePrefetch = 8,
            ScheduleWindow = "00:00-23:59",
            AcceptNewJobs = true
        };

        var result = WorkerConfigValidator.Validate(cfg, SampleCapabilities());
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("max_cpu_cores"));
        Assert.Contains(result.Errors, e => e.Contains("cpu_allowed_list"));
        Assert.Contains(result.Errors, e => e.Contains("ram_safe_limit_gb"));
    }

    [Fact]
    public void Validate_InvalidScheduleWindow_ReturnsError()
    {
        var cfg = new WorkerConfigDto
        {
            MaxProcesses = 2,
            CpuCoresAffinity = "0-1",
            QueuePrefetch = 4,
            ScheduleWindow = "25:00-99:99",
            AcceptNewJobs = true
        };

        var result = WorkerConfigValidator.Validate(cfg, SampleCapabilities());
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("schedule_window"));
    }

    [Fact]
    public void TryParseCpuList_SupportsRangesAndSingles()
    {
        Assert.True(WorkerConfigValidator.TryParseCpuList("0-3,6,7", out var cores, out var err));
        Assert.Null(err);
        Assert.Equal([0, 1, 2, 3, 6, 7], cores);
    }
}

