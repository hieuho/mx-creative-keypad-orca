namespace Loupedeck.OmpDeckPlugin
{
    using System;
    using System.IO;

    // Whether the omp extension that reports sessions is installed. Read-only: install.sh puts it in
    // ~/.omp/agent/extensions; this plugin never writes there.
    public static class DeckStatus
    {
        private static DateTime _checkedAt = DateTime.MinValue;
        private static Boolean _installed;

        public static Boolean Installed
        {
            get
            {
                if (DateTime.UtcNow - _checkedAt < TimeSpan.FromSeconds(5))
                {
                    return _installed;
                }

                _checkedAt = DateTime.UtcNow;
                try
                {
                    _installed = File.Exists(DeckConfig.ExtensionPath);
                }
                catch
                {
                    _installed = false;
                }

                return _installed;
            }
        }
    }
}
