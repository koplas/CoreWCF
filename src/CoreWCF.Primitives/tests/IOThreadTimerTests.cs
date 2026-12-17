// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace CoreWCF.Tests
{
    public class IOThreadTimerTests
    {
        [Theory]
        [InlineData("CoreWCF.Http")]
        [InlineData("CoreWCF.Primitives")]
        public async Task RescheduleAcrossGroupsAndReuseAfterCancellation(string assembly)
        {
            Type type = Assembly.Load(assembly).GetType("CoreWCF.Runtime.IOThreadTimer", true);
            MethodInfo set = type.GetMethod("Set", new[] { typeof(TimeSpan) });
            MethodInfo cancel = type.GetMethod("Cancel");
            void Set(object timer, TimeSpan delay) => set.Invoke(timer, new object[] { delay });
            bool Cancel(object timer) => (bool)cancel.Invoke(timer, null);

            var fired = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int calls = 0;
            Action<object> callback = _ =>
            {
                Interlocked.Increment(ref calls);
                fired.TrySetResult(true);
            };
            object stable = Activator.CreateInstance(type, callback, null, false, 0);
            object transient = Activator.CreateInstance(type, callback, null, true, 0);
            try
            {
                Set(stable, TimeSpan.FromDays(30));
                Set(transient, TimeSpan.FromMinutes(1));
                Assert.True(Cancel(transient));
                Assert.False(Cancel(transient));
                Set(transient, TimeSpan.FromSeconds(30));
                Set(stable, TimeSpan.FromMilliseconds(20));
                Task timeout = Task.Delay(5000, TestContext.Current.CancellationToken);
                Assert.Same(fired.Task, await Task.WhenAny(fired.Task, timeout));
                Assert.False(Cancel(stable));
                Assert.True(Cancel(transient));
                Assert.Equal(1, Volatile.Read(ref calls));
            }
            finally
            {
                Cancel(transient);
                Cancel(stable);
            }
        }
    }
}
