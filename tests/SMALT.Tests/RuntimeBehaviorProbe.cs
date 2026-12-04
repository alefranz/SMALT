using System;
using System.Globalization;
using System.Diagnostics;
using Xunit;

namespace SMALT.Tests
{
    /// <summary>
    /// Shared probe for the runtime behaviours that differ between .NET 10.0.11 and 11.0.0 and
    /// reach SMALT's version-pinned observations (api-decision.md §4 flag outcomes, §5 disposal).
    ///
    /// .NET 11 stamps <c>ActivityTraceFlags.RandomTraceId</c> (0b_10) on the flag byte of a W3C
    /// id the runtime generates with the DEFAULT generator (v11.0.0 Activity.cs:1299-1304, in
    /// GenerateW3CId) and propagates the bit along the W3C ambient chain (v11.0.0
    /// Activity.cs:1501-1516, TryPropagateRandomTraceIdFromParent; a stored W3C-shaped parent-id
    /// string's flag byte is parsed the same way) — hierarchical ids carry no W3C flag byte and
    /// are unchanged on v11. .NET 10 has no such flag, so the enum member cannot be named
    /// against the net10.0 reference assembly — it is spelled as its value here. The bit lands
    /// on the RUNTIME-SUPPLIED W3C id strings, so such an activity's native <c>Id</c> ends
    /// "-02" where .NET 10 ends "-00" (and "-03" where the caller set Recorded, ".NET 10 -01"),
    /// while a synthesised ParentId (no recorded parent trace flags) stays "-00" on both.
    ///
    /// SMALT's contract is bit-scoped and unchanged on both runtimes: the collector captures the
    /// runtime-supplied strings as-is and its AllData never sets the Recorded bit. Tests that
    /// observe the Recorded bit therefore assert it INDEPENDENTLY of the other flag bits
    /// (portable), and pin the full byte per runtime (version-pinned probe).
    ///
    /// .NET 11 additionally seals the raw constructor-versus-dispose registration race (§5): the
    /// ActivitySource constructor sweeps disposed listeners back off its own listener list after
    /// seeding (v11.0.0 ActivitySource.cs:83-93; the pre-publish of IsDisposed is documented at
    /// v11.0.0 ActivityListener.cs:97-100), where .NET 10 leaves a raced raw listener attachment
    /// in place (v10.0.11 ActivitySource.cs:62-73 has no sweep). SMALT's own
    /// <see cref="TestTelemetryCollector"/> guards its callbacks against disposal so it stops
    /// sampling and capturing new activities after disposal on BOTH runtimes; the raw-attachment
    /// observations branch on <see cref="SealsDisposalRegistrationRace"/>.
    /// </summary>
    internal static class RuntimeBehaviorProbe
    {
        /// <summary>The .NET 11 <c>RandomTraceId</c> trace flag, spelled as a value (the member is
        /// absent from the net10.0 reference assembly).</summary>
        public const ActivityTraceFlags RandomTraceIdFlag = (ActivityTraceFlags)0b_10;

        /// <summary>True when the CURRENTLY RUNNING runtime stamps RandomTraceId on
        /// runtime-generated root trace ids (.NET 11+); false on .NET 10.</summary>
        public static bool SetsRandomTraceIdFlag => Environment.Version.Major >= 11;

        /// <summary>True when the CURRENTLY RUNNING runtime seals the source-construction-versus-
        /// listener-disposal registration race by sweeping disposed listeners in the
        /// ActivitySource constructor (.NET 11+); false on .NET 10.</summary>
        public static bool SealsDisposalRegistrationRace => Environment.Version.Major >= 11;

        /// <summary>The flag-byte suffix of a caller-Recorded root activity's native W3C Id:
        /// "-01" on .NET 10; "-03" (Recorded | RandomTraceId) on .NET 11.</summary>
        public static string RecordedRootIdSuffix => SetsRandomTraceIdFlag ? "-03" : "-01";

        /// <summary>The flag-byte suffix of an unflagged root activity's native W3C Id (the
        /// runtime generated its trace id with the default generator): "-00" on .NET 10;
        /// "-02" (RandomTraceId) on .NET 11.</summary>
        public static string UnflaggedRootIdSuffix => SetsRandomTraceIdFlag ? "-02" : "-00";

        /// <summary>Parses the trace-flag byte of a W3C activity id string (the trailing pair of
        /// hex digits).</summary>
        public static ActivityTraceFlags IdFlags(string id)
        {
            Assert.NotNull(id);
            Assert.True(id.Length >= 2, $"Expected a W3C id string, got \"{id}\".");
            return (ActivityTraceFlags)byte.Parse(id.AsSpan(id.Length - 2, 2), NumberStyles.HexNumber);
        }

        /// <summary>Asserts the Recorded bit of a W3C activity id string INDEPENDENTLY of every
        /// other trace flag — the portable half of the flag-outcome assertions.</summary>
        public static void AssertRecordedBitSet(string id)
        {
            Assert.Equal(ActivityTraceFlags.Recorded, IdFlags(id) & ActivityTraceFlags.Recorded);
        }
    }
}
