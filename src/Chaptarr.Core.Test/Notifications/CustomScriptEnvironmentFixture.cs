using System.Collections.Generic;
using System.IO;
using System.Reflection;
using NLog;
using NUnit.Framework;
using NzbDrone.Common.Processes;
using NzbDrone.Core.Books;
using NzbDrone.Core.Notifications;
using NzbDrone.Core.Notifications.CustomScript;

namespace Chaptarr.Core.Test.Notifications
{
    [TestFixture]
    public class CustomScriptEnvironmentFixture
    {
        public class ProcessProxy : DispatchProxy
        {
            public IDictionary<string, string> Environment { get; private set; }

            protected override object Invoke(MethodInfo method, object[] args)
            {
                Environment = (IDictionary<string, string>)args[2];
                return new ProcessOutput();
            }
        }

        [TestCase("Chaptarr_EventType", "AuthorAdded")]
        [TestCase("chaptarr_eventtype", "AuthorAdded")]
        [TestCase("Readarr_EventType", "AuthorAdded")]
        [TestCase("readarr_eventtype", "AuthorAdded")]
        [TestCase("Chaptarr_Author_Name", "Test Author")]
        [TestCase("readarr_author_name", "Test Author")]
        public void sends_each_variable_under_every_supported_name(string name, string expected)
        {
            var processes = DispatchProxy.Create<IProcessProvider, ProcessProxy>();

            Create(processes, "fixture-only").OnAuthorAdded(new Author { Id = 1, Name = "Test Author", Path = "/books/Test Author" });

            var environment = ((ProcessProxy)processes).Environment;
            Assert.That(environment.Keys, Does.Contain(name));
            Assert.That(environment[name], Is.EqualTo(expected));
        }

        [Test]
        [Platform(Include = "Unix")]
        public void script_receives_the_variable_names_with_their_case()
        {
            var folder = Directory.CreateTempSubdirectory("chaptarr-script-");
            try
            {
                var script = Path.Combine(folder.FullName, "env.sh");
                var result = Path.Combine(folder.FullName, "result.txt");
                File.WriteAllText(script, $"#!/bin/sh\nprintf '%s,%s,%s,%s' \"$Chaptarr_EventType\" \"$chaptarr_eventtype\" \"$Readarr_EventType\" \"$readarr_eventtype\" > \"{result}\"\n");
                File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

                Create(new ProcessProvider(LogManager.CreateNullLogger()), script).OnAuthorAdded(new Author { Id = 1, Name = "Test Author", Path = "/books/Test Author" });

                Assert.That(File.ReadAllText(result), Is.EqualTo("AuthorAdded,AuthorAdded,AuthorAdded,AuthorAdded"));
            }
            finally
            {
                folder.Delete(true);
            }
        }

        private static CustomScript Create(IProcessProvider processes, string path)
        {
            return new CustomScript(null, processes, null, LogManager.CreateNullLogger())
            {
                Definition = new NotificationDefinition { Settings = new CustomScriptSettings { Path = path } }
            };
        }
    }
}
