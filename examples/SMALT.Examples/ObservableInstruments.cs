using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Linq;
using SMALT;
using Xunit;

namespace SMALT.Examples.Inspection
{
    public class ObservableInstruments
    {
        [Fact]
        public void ObservableValuesArriveOnlyOnAnExplicitPull_AndReadsNeverPull()
        {
            const string meterName = "SMALT.Examples.Inspection.Observable";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToMeter(meterName));
            using var meter = new Meter(meterName);

            var invocations = 0;
            var openConnections = 3;
            meter.CreateObservableGauge<int>("open.connections", () =>
            {
                invocations++;
                return openConnections;
            });

            var inflight = 1;
            meter.CreateObservableUpDownCounter<int>("inflight.requests", () =>
            {
                invocations++;
                return inflight;
            });

            // Nothing is delivered before the first pull.
            Assert.Empty(telemetry.Measurements);

            telemetry.PullObservableInstruments();
            Assert.Equal(2, invocations);
            var firstPull = telemetry.Measurements;
            Assert.Equal(2, firstPull.Count);
            Assert.Equal(3, Assert.Single(firstPull, measurement => measurement.InstrumentName == "open.connections").Value);
            Assert.Equal(1, Assert.Single(firstPull, measurement => measurement.InstrumentName == "inflight.requests").Value);

            // A read never pulls: no further MeasureFunc invocation.
            _ = telemetry.Measurements;
            Assert.Equal(2, invocations);

            // Each pull re-invokes the MeasureFuncs and delivers the CURRENT
            // values as fresh raw records — no accumulation, delta or
            // deduplication across pulls.
            openConnections = 7;
            inflight = 2;
            telemetry.PullObservableInstruments();

            var all = telemetry.Measurements;
            Assert.Equal(4, all.Count);
            Assert.Equal(new object[] { 3, 7 },
                all.Where(measurement => measurement.InstrumentName == "open.connections")
                   .Select(measurement => measurement.Value)
                   .ToArray());
            Assert.Equal(new object[] { 1, 2 },
                all.Where(measurement => measurement.InstrumentName == "inflight.requests")
                   .Select(measurement => measurement.Value)
                   .ToArray());
        }

        [Fact]
        public void ObservableInstrumentReturningTaggedMeasurementsCapturesEachTaggedSample()
        {
            const string meterName = "SMALT.Examples.Inspection.ObservableTagged";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToMeter(meterName));
            using var meter = new Meter(meterName);

            meter.CreateObservableGauge("queue.depth", () => new Measurement<int>[]
            {
                new(4, new KeyValuePair<string, object?>("queue", "orders")),
                new(1, new KeyValuePair<string, object?>("queue", "notifications"))
            });

            telemetry.PullObservableInstruments();

            var depths = telemetry.Measurements
                .Where(measurement => measurement.InstrumentName == "queue.depth")
                .ToArray();

            Assert.Equal(2, depths.Length);
            var orders = Assert.Single(depths, m => Equals(m.Tags["queue"], "orders"));
            var notifications = Assert.Single(depths, m => Equals(m.Tags["queue"], "notifications"));
            Assert.Equal(4, Assert.IsType<int>(orders.Value));
            Assert.Equal(1, Assert.IsType<int>(notifications.Value));
        }
    }
}
