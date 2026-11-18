using System;
using System.IO;
using System.Linq;
using Anaximander;
using InWorldz.Data.Assets.Stratus;
using log4net.Appender;
using log4net.Core;
using log4net.Repository.Hierarchy;
using NUnit.Framework;
using static UnitTests.Rendering.Jpeg2000Streams;

namespace UnitTests.Rendering;

/// <summary>
/// Review 04a F5: CoreJ2K's process-global logger used to write unstructured WARNING/ERROR lines
/// straight to stderr for every unusual or damaged asset (4000 comment markers gave 12,000 lines).
/// The decoder routes it to log4net at Debug once.
/// </summary>
[TestFixture, Category("Rendering"), NonParallelizable]
public class CoreJ2kLoggingTests {
    private static StratusAsset Asset(byte[] bytes) => new() { Id = Guid.NewGuid(), Type = 0, Data = bytes };

    private static (string Error, string Out, string[] Debug) Capture(Action action) {
        var repository = (Hierarchy)log4net.LogManager.GetRepository(typeof(CoreJ2kDecoder).Assembly);
        var appender = new MemoryAppender();
        var root = repository.Root;
        var level = root.Level; var configured = repository.Configured;
        // The application's own configuration may set a level on this logger or its parents.
        var logger = (Logger)log4net.LogManager.GetLogger(typeof(CoreJ2kDecoder).Assembly, typeof(CoreJ2kDecoder)).Logger;
        var loggerLevel = logger.Level;
        logger.Level = Level.Debug;
        var oldError = Console.Error; var oldOut = Console.Out;
        using var error = new StringWriter(); using var output = new StringWriter();
        appender.ActivateOptions(); root.AddAppender(appender); root.Level = Level.Debug; repository.Configured = true; repository.RaiseConfigurationChanged(EventArgs.Empty);
        string[] events;
        try { Console.SetError(error); Console.SetOut(output); action(); }
        finally {
            Console.SetError(oldError); Console.SetOut(oldOut);
            events = appender.GetEvents().Select(e => $"{e.LoggerName}: {e.RenderedMessage}").ToArray(); // before Close clears them
            root.RemoveAppender(appender); root.Level = level; logger.Level = loggerLevel; repository.Configured = configured;
        }
        return (error.ToString(), output.ToString(), events);
    }

    [Test]
    public void CommentFloodAndDamagedStreamsWriteNothingToTheConsoleAndGoToLog4netAtDebug() {
        var spec = new Spec(64, 64);
        byte[] packets = Visiting(PacketCount(spec, 64, 64) + 8);
        byte[] flooded = MainHeaderWith(spec, Comments(4000)).Concat(TilePart(0, packets)).Concat(new byte[] { 255, 217 }).ToArray();
        // Lengths intact but every packet header is 0xFF bytes: CoreJ2K logs an ERROR and throws.
        byte[] damaged = MainHeader(spec).Concat(TilePart(0, Enumerable.Repeat((byte)0xff, 4096).ToArray())).Concat(new byte[] { 255, 217 }).ToArray();
        // No EOC: CoreJ2K logs "EOC marker is missing" at WARNING.
        byte[] noEoc = MainHeader(spec).Concat(TilePart(0, packets)).ToArray();

        var (error, output, debug) = Capture(() => {
            Assert.That(BoundedTextureDecoder.Decode(Asset(flooded)).Rgba, Has.Length.EqualTo(64 * 64 * 4));
            Assert.Throws<InvalidDataException>(() => BoundedTextureDecoder.Decode(Asset(damaged)));
            Assert.That(BoundedTextureDecoder.Decode(Asset(noEoc)).Rgba, Has.Length.EqualTo(64 * 64 * 4));
        });
        Assert.That(error, Is.Empty, "nothing reaches Console.Error");
        Assert.That(output, Is.Empty, "nothing reaches Console.Out");
        Assert.That(debug.Where(m => m.StartsWith("Anaximander.CoreJ2kDecoder: CoreJ2K severity")), Is.Not.Empty,
            "the library's messages are available at Debug");
        Assert.That(debug.Any(m => m.Contains("EOC marker is missing")), Is.True);
    }
}
