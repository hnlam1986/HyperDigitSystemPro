using System.Text.RegularExpressions;
using Mod03.Orchestrator.Contracts;

namespace Mod03.Orchestrator.Services;

public sealed record WorkerConfigValidationResult(bool IsValid, IReadOnlyList<string> Errors, IReadOnlyList<string> Warnings);

/// <summary>
/// Enforces SRS v3.3 Section 5.8.2 HTTP 422 validation rules against live cgroup v2 / host capabilities.
/// </summary>
public static partial class WorkerConfigValidator
{
    [GeneratedRegex(@"^([01][0-9]|2[0-3]):[0-5][0-9]-([01][0-9]|2[0-3]):[0-5][0-9]$")]
    private static partial Regex ScheduleWindowRegex();

    public static bool TryParseCpuList(string? spec, out List<int> cores, out string? error)
    {
        cores = [];
        error = null;
        if (string.IsNullOrWhiteSpace(spec))
        {
            error = "cpu_cores_affinity không được để trống.";
            return false;
        }

        var set = new SortedSet<int>();
        foreach (var rawPart in spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (rawPart.Contains('-'))
            {
                var bounds = rawPart.Split('-', StringSplitOptions.TrimEntries);
                if (bounds.Length != 2
                    || !int.TryParse(bounds[0], out int start)
                    || !int.TryParse(bounds[1], out int end)
                    || start < 0
                    || end < start)
                {
                    error = $"Khoảng CPU không hợp lệ: '{rawPart}'.";
                    return false;
                }
                for (int c = start; c <= end; c++)
                {
                    set.Add(c);
                }
            }
            else
            {
                if (!int.TryParse(rawPart, out int single) || single < 0)
                {
                    error = $"Chỉ số CPU không hợp lệ: '{rawPart}'.";
                    return false;
                }
                set.Add(single);
            }
        }

        if (set.Count == 0)
        {
            error = "Danh sách cpu_cores_affinity rỗng.";
            return false;
        }

        cores = set.ToList();
        return true;
    }

    public static WorkerConfigValidationResult Validate(
        WorkerConfigDto config,
        WorkerCapabilitiesDto? capabilities,
        double estimatedRamPerProcessGb = 3.0)
    {
        var errors = new List<string>();
        var warnings = new List<string>();

        if (config.MaxProcesses < 1)
        {
            errors.Add("max_processes phải >= 1.");
        }

        if (config.QueuePrefetch < 1)
        {
            errors.Add("queue_prefetch phải >= 1.");
        }

        if (string.IsNullOrWhiteSpace(config.ScheduleWindow) || !ScheduleWindowRegex().IsMatch(config.ScheduleWindow))
        {
            errors.Add("schedule_window phải có định dạng HH:MM-HH:MM (ví dụ: 07:00-23:00).");
        }

        if (!TryParseCpuList(config.CpuCoresAffinity, out var requestedCores, out var parseErr))
        {
            errors.Add(parseErr ?? "cpu_cores_affinity không hợp lệ.");
        }

        if (capabilities is not null)
        {
            if (config.MaxProcesses > capabilities.MaxCpuCores)
            {
                errors.Add(
                    $"max_processes ({config.MaxProcesses}) vượt quá trần CPU thực tế max_cpu_cores ({capabilities.MaxCpuCores}).");
            }

            if (requestedCores.Count > 0 && capabilities.CpuAllowedList.Count > 0)
            {
                var allowedSet = capabilities.CpuAllowedList.ToHashSet();
                var disallowed = requestedCores.Where(c => !allowedSet.Contains(c)).ToList();
                if (disallowed.Count > 0)
                {
                    errors.Add(
                        $"cpu_cores_affinity chứa nhân ngoài cpu_allowed_list: [{string.Join(", ", disallowed)}].");
                }
            }

            if (requestedCores.Count > 0 && config.MaxProcesses > requestedCores.Count)
            {
                warnings.Add(
                    $"max_processes ({config.MaxProcesses}) lớn hơn số nhân đã chọn ({requestedCores.Count}).");
            }

            double estimatedRamGb = config.MaxProcesses * estimatedRamPerProcessGb;
            if (capabilities.RamSafeLimitGb > 0 && estimatedRamGb > capabilities.RamSafeLimitGb)
            {
                errors.Add(
                    $"Ước tính RAM ({estimatedRamGb:F1} GB = {config.MaxProcesses} x {estimatedRamPerProcessGb:F1} GB) vượt quá ram_safe_limit_gb ({capabilities.RamSafeLimitGb:F2} GB).");
            }

            if (config.MaxProcesses > capabilities.RecommendedMaxProcesses)
            {
                warnings.Add(
                    $"max_processes ({config.MaxProcesses}) vượt mức khuyến nghị recommended_max_processes ({capabilities.RecommendedMaxProcesses}).");
            }

            if (capabilities.GpuAvailable)
            {
                int gpuSafeMax = capabilities.GpuRecommendedMaxConcurrent > 0
                    ? capabilities.GpuRecommendedMaxConcurrent
                    : 2;
                if (config.GpuMaxConcurrent < 0 || config.GpuMaxConcurrent > gpuSafeMax)
                {
                    errors.Add(
                        $"gpu_max_concurrent ({config.GpuMaxConcurrent}) vượt mức an toàn khuyến nghị ({gpuSafeMax} cho {capabilities.GpuVramTotalMb} MB VRAM).");
                }
            }
            else if (config.GpuMaxConcurrent < 0 || config.GpuMaxConcurrent > 4)
            {
                errors.Add("gpu_max_concurrent phải nằm trong [0, 4].");
            }

            int maxHybridCpu = Math.Min(2, capabilities.MaxCpuCores);
            if (config.HybridCpuSlots < 0 || config.HybridCpuSlots > maxHybridCpu)
            {
                errors.Add(
                    $"hybrid_cpu_slots ({config.HybridCpuSlots}) vượt mức an toàn khuyến nghị [0, {maxHybridCpu}].");
            }
        }
        else
        {
            if (config.GpuMaxConcurrent < 0 || config.GpuMaxConcurrent > 2)
            {
                errors.Add("gpu_max_concurrent phải nằm trong [0, 2].");
            }
            if (config.HybridCpuSlots < 0 || config.HybridCpuSlots > 2)
            {
                errors.Add("hybrid_cpu_slots phải nằm trong [0, 2].");
            }
        }

        if (config.GpuMaxTempC < 60 || config.GpuMaxTempC > 78)
        {
            errors.Add("gpu_max_temp_c phải nằm trong khoảng an toàn khuyến nghị [60°C, 78°C].");
        }

        if (config.CpuOcrMaxPercent < 30 || config.CpuOcrMaxPercent > 80)
        {
            errors.Add("cpu_ocr_max_percent phải nằm trong khoảng an toàn khuyến nghị [30%, 80%].");
        }

        if (config.RecBatchSize < 1 || config.RecBatchSize > 16)
        {
            errors.Add("rec_batch_size phải nằm trong khoảng an toàn khuyến nghị [1, 16].");
        }

        return new WorkerConfigValidationResult(errors.Count == 0, errors, warnings);
    }
}

