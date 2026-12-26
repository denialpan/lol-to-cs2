using System.Text;
using LeagueVfxViewer.Models;
using LeagueVfxViewer.Source2;

namespace LeagueVfxViewer.Services;

public static class Source2Analysis
{
    public static string Report(ParticleSystemDefinition root, bool includeChildren, bool exportTextures = true, bool exportModels = false) =>
        Analyze(root, includeChildren, null, exportTextures: exportTextures, exportModels: exportModels);

    internal static string Analyze(ParticleSystemDefinition root, bool includeChildren,
        Action<ParticleSystemDefinition, ParticleEmitterDefinition, Emission>? onSchedule, float durationScale = 1, bool exportTextures = true, bool exportModels = false)
    {
        var systems = new Queue<ParticleSystemDefinition>();
        var seen = new HashSet<ParticleSystemDefinition>(ReferenceEqualityComparer.Instance);
        systems.Enqueue(root);
        var body = new StringBuilder();
        int drafts = 0, total = 0, missing = 0;
        var counts = new int[Enum.GetValues<PortStatus>().Length];
        while (systems.TryDequeue(out var system))
        {
            if (!seen.Add(system)) continue;
            body.AppendLine().AppendLine(system.DisplayName);
            foreach (var emitter in system.Emitters)
            {
                total++;
                body.AppendLine().AppendLine($"  {emitter.Name}   ·   {ParticleAudit.SourceType(emitter)}   ·   {emitter.BlendMode}");
                if (includeChildren && !emitter.Disabled)
                {
                    foreach (var link in emitter.Children)
                    {
                        if (link.System != null) systems.Enqueue(link.System);
                        else missing++;
                        body.AppendLine($"    On {(emitter.EmitOnDeath ? "death" : "birth")} → {link.System?.Name ?? "unresolved"} (eligible bursts use events, continuous trails sample the live parent)");
                    }
                }
                if (emitter.Disabled)
                {
                    counts[(int)PortStatus.Disabled]++;
                    body.AppendLine("    Disabled in source");
                    continue;
                }

                var schedule = Schedule(emitter, out var reason);
                var audit = ParticleAudit.Inspect(emitter, true, schedule, reason, exportTextures, exportModels);
                counts[(int)audit.Status]++;
                body.AppendLine($"    {audit.Status}  |  {audit.Renderer}");
                foreach (var issue in audit.Reasons) body.AppendLine($"      - {issue}");
                if (emitter.UnreadFields.Length > 0)
                    body.AppendLine("    Unread BIN fields  |  " + string.Join(", ", emitter.UnreadFields.Select(ParticleAudit.FieldName)));
                if (onSchedule == null && (emitter.TexturePath != null || emitter.TextureHash != 0 || emitter.Texture != null))
                    body.AppendLine(emitter.Texture == null ? "    Texture missing" :
                        $"    {emitter.Material.Maps().Count(m => m.Image != null)} secondary maps loaded" +
                        (emitter.Material.Drive != null ? " · alpha erosion" : "") +
                        (emitter.FrameCount > 1 ? " · flipbook" : ""));
                if (schedule == null) continue;
                drafts++;
                onSchedule?.Invoke(system, emitter, schedule);
                schedule = schedule.Stretch(durationScale);
                var life = schedule.Persistent ? "until stopped" : schedule.Lifespan == schedule.MaxLifespan ? $"{schedule.Lifespan:0.###} s" :
                    $"{schedule.Lifespan:0.###}–{schedule.MaxLifespan:0.###} s";
                body.AppendLine($"    {schedule.Sources} · delay {schedule.Delay:0.###} s · lifespan {life}");
                if (onSchedule == null && root.Emitters.Count == 1 && ReferenceEquals(system, root))
                    body.AppendLine().AppendLine(schedule.ToVpcf());
            }
        }
        return $"{seen.Count} systems · {drafts} of {total} emitters with timing drafts · {missing} unresolved links\n" +
            (onSchedule == null ? "Select a single emitter for its KV3 timing draft. Motion, rendering, assets and child triggers are not generated. " : "") +
            "Source 2 mapping audit  |  " + string.Join("  |  ", Enum.GetValues<PortStatus>()
                .Where(status => counts[(int)status] > 0).Select(status => $"{counts[(int)status]} {status}")) +
            "\nSkipped layers have no export. Missing means a behavior is lost. Approximate means a sampled or simplified mapping. " +
            "Control layers do not draw. NoFlag means no rule fired. Unread fields are review leads, not confirmed visual defects.\n" +
            ParticleAudit.MappingGuide + "\n" + body;
    }

    internal static Emission? Schedule(ParticleEmitterDefinition emitter, out string reason)
    {
        reason = "";
        // Gate continuous emission without restarting particles still alive in the off phase.
        var periodic = emitter.Loop && emitter.Period > 0 && float.IsFinite(emitter.Period) &&
            emitter.ActiveDuration > 0 && emitter.ActiveDuration < emitter.Period && emitter.StartDelay == 0 &&
            emitter.EmitterLifetime == 0 && float.IsPositiveInfinity(emitter.StopTime) &&
            emitter.BurstCount == 0 && !emitter.SingleParticle && emitter.ParticleLifetime.Keys.Count == 0;
        if (!periodic && emitter.Loop && (emitter.Period > 0 || emitter.EmitterLifetime > 0))
        {
            // Keep continuous emitters alive through the off phase. Discrete
            // bursts use a restart on their own layer, never on the whole effect.
            if (!float.IsPositiveInfinity(emitter.StopTime) || !float.IsFinite(emitter.Period) ||
                emitter.SingleParticle && emitter.ParticleLifetime.Constant == -1)
            {
                reason = "Repeated emission cycles need custom timing";
                return null;
            }
        }
        var count = (long)emitter.BurstCount + (emitter.SingleParticle ? Math.Max(1, (int)emitter.Rate) : 0);
        var rate = emitter.SingleParticle ? 0 : emitter.Rate;
        if (emitter.SinglePulse) (count, rate) = (1, 0);
        var phase = new[] { emitter.EmitterLifetime, emitter.ActiveDuration, emitter.Period }
            .Where(t => t > 0).DefaultIfEmpty(1).Min();
        var duration = emitter.EmitterLifetime;
        if (emitter.ActiveDuration > 0)
            duration = duration > 0 ? Math.Min(duration, emitter.ActiveDuration) : emitter.ActiveDuration;
        if (float.IsFinite(emitter.StopTime))
        {
            var remaining = emitter.StopTime - emitter.StartDelay;
            if (remaining <= 0)
            {
                reason = "Event ends before emission starts";
                return null;
            }
            duration = duration > 0 ? Math.Min(duration, remaining) : remaining;
        }
        var cycle = emitter.Loop ? (emitter.Period > 0 ? emitter.Period : emitter.EmitterLifetime) : 0;
        if (!periodic && cycle > 0)
            duration = duration > 0 ? Math.Min(duration, cycle) : cycle;
        var lifetime = emitter.ParticleLifetime;
        var persistent = emitter.SingleParticle && lifetime.Constant == -1 && lifetime.Keys.Count == 0 &&
            lifetime.Probabilities.Count == 0;
        // Supply a valid nominal lifespan to Source. Only end-cap decay retires this particle.
        if (persistent) lifetime = new(1);
        var ages = Samples(lifetime, rate == 0 ? 0 : duration > 0 ? duration / phase : Math.Max(1, lifetime.Keys.LastOrDefault()?.Time ?? 1));
        var probability = Samples(lifetime.Probabilities.FirstOrDefault() ?? new(1), 1);
        var limits = from a in new[] { ages.Min(k => k.Value), ages.Max(k => k.Value) }
                     from b in new[] { probability.Min(k => k.Value), probability.Max(k => k.Value) }
                     select a * b;
        var minLife = limits.Min();
        var maxLife = limits.Max();
        if (count > int.MaxValue || count < 0 || (count == 0 && rate == 0) ||
            !float.IsFinite(emitter.Rate) || emitter.Rate < 0 || emitter.Rate >= int.MaxValue ||
            !float.IsFinite(emitter.StartDelay) || emitter.StartDelay < 0 ||
            !float.IsFinite(emitter.EmitterLifetime) || emitter.EmitterLifetime < 0 ||
            !float.IsFinite(minLife) || !float.IsFinite(maxLife) || maxLife <= 0)
        {
            reason = "No supported fixed emission schedule";
            return null;
        }
        // A burst samples emitter age zero. Continuous births sample the
        // collection clock, with an independent random draw per particle.
        var varying = ages.Any(k => k.Value != ages[0].Value);
        var random = probability.Any(k => k.Value != probability[0].Value);
        return new Emission((int)count, rate, emitter.StartDelay, duration, Math.Max(0.016f, minLife))
        {
            Persistent = persistent, Period = periodic ? emitter.Period : 0,
            Restart = !periodic && cycle > 0 ? cycle : 0,
            MaxLifespan = Math.Max(0.016f, maxLife),
            LifetimeSeconds = varying ? ages.Select(k => (emitter.StartDelay + k.Time * phase,
                Math.Max(.016f, k.Value * (random ? 1 : probability[0].Value)))).ToArray() : [],
            LifetimeDistribution = random && (varying || probability.Length > 2)
                ? probability.Select(k => (k.Time, varying ? k.Value : Math.Max(.016f, k.Value * ages[0].Value))).ToArray() : []
        };
    }

    private static ParticleKey<float>[] Samples(ParticleCurve<float> curve, float end) =>
        curve.Keys.Select(k => k.Time).Where(t => t > 0 && t < end).Append(0).Append(end)
            .Distinct().Order().Select(t => new ParticleKey<float>(t, curve.Evaluate(t, float.Lerp))).ToArray();
}
