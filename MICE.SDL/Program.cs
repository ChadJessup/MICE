using System;
using System.IO;

namespace MICE.SDL
{
    public static class Program
    {
        /// <summary>
        /// Starts the SDL3 front end; a ROM path on the command line is loaded straight away.
        /// </summary>
        [STAThread]
        public static void Main(string[] args)
        {
            using var frontEnd = new SdlFrontEnd();
            frontEnd.Run(args.Length > 0 && File.Exists(args[0]) ? args[0] : null);
        }
    }
}
