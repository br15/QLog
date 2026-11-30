using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;

namespace QLog
{
    /// <summary>
    /// This library provides a fast and light weight application wide logging facility in a multi-threaded environment. qLog is itself a 
    /// multi-threaded library. This library was originally designed to simply log to an out put file. Over time, support for other output destination 
    /// were added such as EventLog, Message Queue, various flavours of database and various flavours of cloud storage. After a while (15 years) 
    /// I decided to get back to basics and stop trying to support every output type possible and just concentrate on the core purpose of the
    /// library. This code is the fruits of my labour. 
    /// 
    /// Usage:
    /// 
    ///     Log.LogLevel = Log.Level.INFO;    // The default level is WARN, so Info messages are ignored until you lower it.
    ///     Log.Info($"An informational log message with an embedded variable at the end '{someVar}'.");
    ///     
    ///     // Avoid the cost of building an expensive message when its level is disabled:
    ///     if (Log.IsEnabled(Log.Level.DEBUG)) Log.Debug($"Expensive: {Dump(obj)}");
    ///     
    /// Note: Call Log.Shutdown() when your application is closing. The worker thread is a background thread and Shutdown is also invoked
    /// automatically on process exit, but calling it explicitly guarantees all queued messages are written before you continue.
    ///     
    /// </summary>
    public static class Log
    {
        #region Private data members.

        // ---- State shared between producers and the worker. Guarded by queueLock. ----
        private static readonly object queueLock = new object();
        private static Queue<LogMessage> incoming = new Queue<LogMessage>();
        private static Thread worker;                 // Started lazily on the first message that is actually logged.
        private static bool shutdownRequested;
        private static long seqNo;                    // Every entry in the log file gets its own sequence number. A simple way to see if any messages are missing.

        // Used to tell ProcessLogMessageQueue method that it has work to do or that we are shutting down.
        private static readonly AutoResetEvent workToDoEvent = new AutoResetEvent(false);

        // ---- State used only by the worker thread. No locking required. ----
        private static Queue<LogMessage> processing = new Queue<LogMessage>();   // Swapped with 'incoming' to take a whole batch under one lock.
        private static StreamWriter swLogFile;
        private static string logFileName;
        private static int linesWritten;
        private static int logFilesWritten;
        private static DateTime fileDay;              // The date the current log file was created (used for DAILY switching).
        private static DateTime fileHour;             // The date + hour the current log file was created (used for HOURLY switching).
        private static DateTime nextFileAttemptUtc = DateTime.MinValue;   // Back-off so we don't hammer a broken disk/directory.

        // Get the machine name, application name and process id once here so we never have to again. Used to generate a log file name.
        private static readonly string machineName = Environment.MachineName;
        private static readonly string processId = GetProcessId();
        private static readonly string applicationName = GetApplicationName();

        // ---- Settings. ----
        private static volatile Level currentLevel = Level.WARN;
        private static volatile SwitchLogOptions switchLog = SwitchLogOptions.NEVER;
        private static long maximumLinesInLog = 1000000;
        private static volatile int maximumQueuedMessages = 1000000;

        // The log file will be written to the same directory that the calling application resides in.
        private static volatile string destinationDirectory = AppDomain.CurrentDomain.BaseDirectory;

        // ---- Constants. ----
        private const char CarriageReturn = '\r';
        private const char LineFeed = '\n';
        private static readonly char[] LineBreakChars = { CarriageReturn, LineFeed };
        private static readonly char[] PathSeparators = { '\\', '/' };
        private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);

        private const int FileStreamBufferSize = 4 * 1024;       // Bytes.
        private const int WriterBufferSize = 32 * 1024;          // Chars. We flush once per batch, not once per line.
        private const int ShutdownWaitMilliseconds = 5000;       // How long Shutdown waits for the worker to drain the queue.
        private const int RetryDelaySeconds = 5;                 // How long to wait before retrying after a file error.

        // When do you want to switch to a new log file?
        // Note: DAILY switches at midnight, HOURLY switches on the hour.
        public enum SwitchLogOptions { NEVER, DAILY, HOURLY, NUMBER_OF_LINES = 4, NUMBER_OF_LINES_OR_DAILY = NUMBER_OF_LINES + DAILY, NUMBER_OF_LINES_OR_HOURLY = NUMBER_OF_LINES + HOURLY }

        // The level of message that will be written to the log. For example, if the user specifies a level of WARN, only WARN messages and 
        // above (ERROR, CRITICAL) will be written to the log. If the user specifies OFF, no messages will be logged.
        public enum Level { DEBUG, VERBOSE, INFO, WARN, ERROR, CRITICAL, OFF }
        #endregion

        #region Public API.
        #region Public Properties. Before calling any of the logging methods, the follow options should be set. If the default values work for you, feel free to continue.

        /// <summary>
        /// The maximum number of lines per log file when a NUMBER_OF_LINES* switch option is used. Must be at least 1. Default is 1,000,000.
        /// </summary>
        public static long MaximumLinesInLog
        {
            get { return Interlocked.Read(ref maximumLinesInLog); }
            set
            {
                if (value < 1) throw new ArgumentOutOfRangeException(nameof(value), "MaximumLinesInLog must be at least 1.");
                Interlocked.Exchange(ref maximumLinesInLog, value);
            }
        }

        /// <summary>
        /// The maximum number of messages allowed to wait in memory for the worker thread. If the disk can't keep up and this limit is
        /// reached, new messages are dropped (visible as a gap in the sequence numbers). Set to int.MaxValue to disable the limit.
        /// </summary>
        public static int MaximumQueuedMessages
        {
            get { return maximumQueuedMessages; }
            set
            {
                if (value < 1) throw new ArgumentOutOfRangeException(nameof(value), "MaximumQueuedMessages must be at least 1.");
                maximumQueuedMessages = value;
            }
        }

        public static SwitchLogOptions SwitchLog
        {
            get { return switchLog; }
            set { switchLog = value; }
        }

        // The default log level is WARN.
        public static Level LogLevel
        {
            get { return currentLevel; }
            set { currentLevel = value; }
        }

        /// <summary>
        /// The directory log files are written to. A change takes effect the next time a log file is created.
        /// </summary>
        public static string DestinationDirectory
        {
            get { return destinationDirectory; }
            set
            {
                if (string.IsNullOrEmpty(value)) return;

                try
                {
                    // Does nothing if the directory already exists.
                    Directory.CreateDirectory(value);
                    destinationDirectory = value;
                }
                catch (Exception ex)
                {
                    // Not possible to log this error as we don't have a log to write to.
                    throw new IOException($"qLog could not create its log file directory: {value}", ex);
                }
            }
        }

        /// <summary>
        /// Raised (on the thread where it happened) when qLog itself hits a problem, such as being unable to create or write a log file.
        /// Handlers must not throw and should return quickly. The error is also written to the debugger output.
        /// </summary>
        public static event Action<Exception> InternalError;
        #endregion Properties.

        /// <summary>
        /// Returns true if a message of the given level would be written. Use it to skip building expensive message text.
        /// </summary>
        public static bool IsEnabled(Level level)
        {
            return level != Level.OFF && level >= currentLevel;
        }

        /// <summary>
        /// Stops the worker thread after it has written everything that was queued before this call. This is also called automatically 
        /// when the process exits. Messages logged after this call are ignored.
        /// </summary>
        public static void Shutdown()
        {
            Thread w;

            lock (queueLock)
            {
                // We should only do this once.
                if (shutdownRequested) return;

                // Indicate that we are about to shutdown. Taking this flag under the same lock the producers use guarantees that every message
                // that made it into the queue before this point will be seen by the worker's final batch.
                shutdownRequested = true;
                w = worker;
            }

            // If nothing was ever logged there is no worker and no file. 
            if (w == null) return;

            // Wake up the worker so that it can drain the queue and exit, then wait for it (unless we ARE the worker).
            workToDoEvent.Set();
            if (Thread.CurrentThread != w)
            {
                w.Join(ShutdownWaitMilliseconds);
            }
        }

        #region Message logging methods.
        // The caller name is supplied by the compiler (no stack walking), so it is correct in Release builds and costs nothing at run time.
        public static void Debug(string msg, [CallerMemberName] string member = "", [CallerFilePath] string file = "") { QueueMessage(msg, Level.DEBUG, member, file); }
        public static void Verbose(string msg, [CallerMemberName] string member = "", [CallerFilePath] string file = "") { QueueMessage(msg, Level.VERBOSE, member, file); }
        public static void Info(string msg, [CallerMemberName] string member = "", [CallerFilePath] string file = "") { QueueMessage(msg, Level.INFO, member, file); }
        public static void Warn(string msg, [CallerMemberName] string member = "", [CallerFilePath] string file = "") { QueueMessage(msg, Level.WARN, member, file); }
        public static void Error(string msg, [CallerMemberName] string member = "", [CallerFilePath] string file = "") { QueueMessage(msg, Level.ERROR, member, file); }
        public static void Critical(string msg, [CallerMemberName] string member = "", [CallerFilePath] string file = "") { QueueMessage(msg, Level.CRITICAL, member, file); }
        #endregion

        #endregion

        #region Producer side (runs on the caller's thread).

        private static void QueueMessage(string message, Level level, string member, string file)
        {
            // Don't waste our time if we aren't logging this level of message.
            if (level < currentLevel) return;

            // Don't allow empty messages.
            if (string.IsNullOrWhiteSpace(message)) return;

            try
            {
                // Everything that doesn't need the lock is done before we take it, so callers don't serialise on it.
                int threadId = Thread.CurrentThread.ManagedThreadId;
                string caller = BuildCaller(member, file);
                string text = RemoveCrLf(message);   // Strings are immutable, so this is the value at the time of calling.

                lock (queueLock)
                {
                    if (shutdownRequested) return;

                    // The sequence number and timestamp are taken under the lock so they always agree with the queue order.
                    long seq = ++seqNo;

                    // Drop the message if the worker has fallen too far behind. The gap in the sequence numbers shows it happened.
                    if (incoming.Count >= maximumQueuedMessages) return;

                    EnsureWorkerStarted();
                    incoming.Enqueue(new LogMessage(level, seq, DateTime.Now, threadId, caller, text));
                }

                // Tell the worker thread (ProcessLogMessageQueue()) it has work to do.
                workToDoEvent.Set();
            }
            catch (Exception ex)
            {
                // This error can also be detected by a gap in the sequence numbers in the log.
                ReportInternalError(ex);
            }
        }

        // Must be called with queueLock held.
        private static void EnsureWorkerStarted()
        {
            if (worker != null) return;

            // The worker is a BACKGROUND thread so it can never keep the process alive if the application forgets to call Shutdown.
            Thread t = new Thread(ProcessLogMessageQueue)
            {
                Name = "qLog Worker",
                IsBackground = true
            };
            t.Start();
            worker = t;

            // Make sure everything queued is written when the process exits.
            AppDomain.CurrentDomain.ProcessExit += CallerTerminating;
        }

        private static void CallerTerminating(object sender, EventArgs e)
        {
            Shutdown();
        }

        /// <summary>
        /// Builds "FileName.Member" from the values the compiler supplied. The file name is used as a stand-in for the class name.
        /// </summary>
        private static string BuildCaller(string member, string file)
        {
            string typeName = "?";

            if (!string.IsNullOrEmpty(file))
            {
                // Done by hand rather than with Path.* so a path compiled on Windows still works when run on Linux/macOS.
                int start = file.LastIndexOfAny(PathSeparators) + 1;
                int dot = file.LastIndexOf('.');
                int length = (dot > start ? dot : file.Length) - start;
                if (length > 0) typeName = file.Substring(start, length);
            }

            return typeName + "." + (string.IsNullOrEmpty(member) ? "?" : member);
        }

        private static string RemoveCrLf(string message)
        {
            // Keep each message on a single line. Nothing to do (and nothing to allocate) for the usual case.
            if (message.IndexOfAny(LineBreakChars) < 0) return message;

            return message.Replace(CarriageReturn, ' ').Replace(LineFeed, ' ');
        }
        #endregion

        #region Worker side (runs on the "qLog Worker" thread only).

        /// <summary>
        /// This method runs on its own thread to improve performance. 
        /// Please note that I do not use WriteLineAsync as tests have shown that when we are very stressed WriteLineAsync is actually much slower.
        /// </summary>
        private static void ProcessLogMessageQueue()
        {
            try
            {
                bool stopping = false;

                while (!stopping)
                {
                    // Wait for a message to be put on the queue (or for Shutdown).
                    workToDoEvent.WaitOne();

                    // Take the whole queue in one go. 'processing' is always empty here, so swapping hands us everything that is waiting
                    // and gives producers a fresh empty queue. The shutdown flag is read under the same lock, so if it is set, 
                    // this batch is guaranteed to contain every message that was ever accepted.
                    lock (queueLock)
                    {
                        Queue<LogMessage> swap = incoming;
                        incoming = processing;
                        processing = swap;
                        stopping = shutdownRequested;
                    }

                    try
                    {
                        WriteBatch();
                    }
                    catch (Exception ex)
                    {
                        // Should never happen (WriteBatch handles its own errors), but a logger must never take the application down.
                        ReportInternalError(ex);
                    }
                }
            }
            finally
            {
                // We are shutting down. Close the log file (deleting it if it is empty). This prevents a build up of empty files.
                CloseLogFile();
            }
        }

        private static void WriteBatch()
        {
            bool wroteSomething = false;

            while (processing.Count > 0)
            {
                // Always remove the message first so a failure can never make us process the same message forever.
                LogMessage message = processing.Dequeue();

                try
                {
                    // Before we write this message, check whether it should be written to a new log file. 
                    if (!PrepareLogFile())
                    {
                        // There is no log file to write to right now (we are backing off after an error). The message is lost, which 
                        // can be detected by a gap in the sequence numbers.
                        continue;
                    }

                    swLogFile.WriteLine(message.ToString());

                    // Keep track of how many lines have been written to this specific log file.
                    ++linesWritten;
                    wroteSomething = true;
                }
                catch (Exception ex)
                {
                    ReportInternalError(ex);
                    AbandonLogFile();
                }
            }

            // Flush once per batch rather than once per line. Under load this is dramatically cheaper, and when the queue is quiet
            // (one message per batch) it behaves exactly like flushing every line, so we still don't lose anything if we crash.
            if (wroteSomething && swLogFile != null)
            {
                try
                {
                    swLogFile.Flush();
                }
                catch (Exception ex)
                {
                    ReportInternalError(ex);
                    AbandonLogFile();
                }
            }
        }

        /// <summary>
        /// Makes sure there is a log file to write to, switching to a new one if required.
        /// </summary>
        /// <returns>False if no log file is available.</returns>
        private static bool PrepareLogFile()
        {
            DateTime now = DateTime.Now;

            // Force the creation of the log file if this is the first time this method has been called (or the last one failed).
            if (swLogFile != null && !SwitchRequired(now)) return true;

            // After an error, wait a while before trying again.
            if (swLogFile == null && DateTime.UtcNow < nextFileAttemptUtc) return false;

            // Close our current log file if we have one. 
            CloseLogFile();

            return CreateLogFile(now);
        }

        private static bool SwitchRequired(DateTime now)
        {
            // Have any of our switch conditions been met?
            switch (switchLog)
            {
                // Never switch from the original log file. Everything in one file.
                case SwitchLogOptions.NEVER:
                    return false;

                // Create a new log file each day. 
                case SwitchLogOptions.DAILY:
                    return now.Date != fileDay;

                // Create a new log file every hour.
                case SwitchLogOptions.HOURLY:
                    return HourOf(now) != fileHour;

                // Create a new log file as soon as it reaches the specified line limit.
                case SwitchLogOptions.NUMBER_OF_LINES:
                    return LineLimitReached();

                // Create a new log file as soon as it reaches the line limit or if the day has changed.
                case SwitchLogOptions.NUMBER_OF_LINES_OR_DAILY:
                    return LineLimitReached() || now.Date != fileDay;

                // Create a new log file as soon as it reaches the line limit or if the hour has changed.
                case SwitchLogOptions.NUMBER_OF_LINES_OR_HOURLY:
                    return LineLimitReached() || HourOf(now) != fileHour;

                default:
                    return false;
            }
        }

        private static bool LineLimitReached()
        {
            return linesWritten >= Interlocked.Read(ref maximumLinesInLog);
        }

        // Truncates a time to the start of its hour. Comparing whole DateTimes (not just the hour number) means we also notice if
        // the application was idle for exactly 24 hours.
        private static DateTime HourOf(DateTime dt)
        {
            return dt.Date.AddHours(dt.Hour);
        }

        private static bool CreateLogFile(DateTime now)
        {
            try
            {
                // In case someone deleted the directory while we were running.
                Directory.CreateDirectory(destinationDirectory);

                int segment = logFilesWritten + 1;
                string path = BuildLogFileName(now, segment);

                // Append never overwrites an existing file. 
                FileStream stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read, FileStreamBufferSize);
                swLogFile = new StreamWriter(stream, Utf8NoBom, WriterBufferSize);

                // Only update our bookkeeping once the file really exists.
                logFileName = path;
                logFilesWritten = segment;
                linesWritten = 0;
                fileDay = now.Date;
                fileHour = HourOf(now);

                return true;
            }
            catch (Exception ex)
            {
                // swLogFile is left null so the next message tries again, after a short delay.
                ReportInternalError(ex);
                nextFileAttemptUtc = DateTime.UtcNow.AddSeconds(RetryDelaySeconds);
                return false;
            }
        }

        private static string BuildLogFileName(DateTime now, int segment)
        {
            string stamp = now.ToString("yyyy'-'MM'-'dd'_'HH'-'mm'-'ss", CultureInfo.InvariantCulture);

            string fileName = string.Concat(
                machineName, "_", applicationName, "_", processId, "_", stamp,
                "_Seg", segment.ToString(CultureInfo.InvariantCulture), ".qlog");

            return Path.Combine(destinationDirectory, fileName);
        }

        /// <summary>
        /// Closes the current log file (if any) and deletes it if nothing was ever written to it. Always leaves swLogFile null.
        /// </summary>
        private static void CloseLogFile()
        {
            StreamWriter writer = swLogFile;
            if (writer == null) return;

            // Null it first so a failure below can never leave us holding a closed writer.
            swLogFile = null;

            try
            {
                // Close flushes and also disposes the underlying stream.
                writer.Close();
            }
            catch (Exception ex)
            {
                ReportInternalError(ex);
            }

            if (linesWritten == 0)
            {
                try
                {
                    FileInfo info = new FileInfo(logFileName);
                    if (info.Exists && info.Length == 0) info.Delete();
                }
                catch (Exception ex)
                {
                    ReportInternalError(ex);
                }
            }
        }

        // Called after a write/flush error: throw the writer away and wait a moment before creating a new file.
        private static void AbandonLogFile()
        {
            CloseLogFile();
            nextFileAttemptUtc = DateTime.UtcNow.AddSeconds(RetryDelaySeconds);
        }
        #endregion

        #region Helper methods.

        private static string GetProcessId()
        {
            using (Process process = Process.GetCurrentProcess())
            {
                return process.Id.ToString(CultureInfo.InvariantCulture);
            }
        }

        private static string GetApplicationName()
        {
            // The name of the running executable minus its extension. Works with any path style and with names containing dots.
            try
            {
                string[] args = Environment.GetCommandLineArgs();
                if (args.Length > 0 && !string.IsNullOrEmpty(args[0]))
                {
                    string name = Path.GetFileNameWithoutExtension(args[0]);
                    if (!string.IsNullOrEmpty(name)) return name;
                }
            }
            catch (Exception)
            {
                // Fall through to the default.
            }

            return "UnknownApp";
        }

        private static void ReportInternalError(Exception ex)
        {
            try
            {
                // Fully qualified because inside this class "Debug" means our own Log.Debug method.
                System.Diagnostics.Debug.WriteLine("qLog internal error: " + ex);

                Action<Exception> handler = InternalError;
                if (handler != null) handler(ex);
            }
            catch (Exception)
            {
                // Nothing more we can do. A faulty handler must never break logging.
            }
        }
        #endregion
    }

    internal struct LogMessage
    {
        public readonly DateTime timestamp;
        public readonly int threadId;
        public readonly Log.Level logLevel;
        public readonly string caller;
        public readonly string message;
        public readonly long seqNo;

        public LogMessage(Log.Level logLevel, long seqNo, DateTime timestamp, int threadId, string caller, string message)
        {
            this.logLevel = logLevel;
            this.seqNo = seqNo;
            this.timestamp = timestamp;
            this.threadId = threadId;
            this.caller = caller;
            this.message = message;
        }

        public override string ToString()
        {
            // Invariant culture so the output is identical on every machine (the '/' and ':' in a custom date format are 
            // otherwise replaced with the current culture's separators, and some calendars even change the year).
            return string.Concat(
                logLevel.ToString(), " ",
                seqNo.ToString(CultureInfo.InvariantCulture), " ",
                timestamp.ToString("dd'/'MM'/'yyyy-HH':'mm':'ss.ffff", CultureInfo.InvariantCulture), " ",
                threadId.ToString(CultureInfo.InvariantCulture), " ",
                caller, " ",
                message);
        }
    }
}
