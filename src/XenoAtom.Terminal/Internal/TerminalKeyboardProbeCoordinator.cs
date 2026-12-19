// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Ansi.Tokens;

namespace XenoAtom.Terminal.Internal;

internal sealed class TerminalKeyboardProbeCoordinator
{
    private readonly object _sync = new();
    private TaskCompletionSource<int?>? _kittyKeyboardQuery;
    private int? _flags;
    private bool _awaitingDa1;

    public void BeginKittyKeyboardQuery()
    {
        lock (_sync)
        {
            _kittyKeyboardQuery?.TrySetCanceled(CancellationToken.None);
            _kittyKeyboardQuery = new TaskCompletionSource<int?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _flags = null;
            _awaitingDa1 = true;
        }
    }

    public void EndKittyKeyboardQuery(bool sent = true)
    {
        lock (_sync)
        {
            _kittyKeyboardQuery = null;
            if (!sent)
            {
                _awaitingDa1 = false;
            }
        }
    }

    public bool HasObservedKittyKeyboardReply
    {
        get
        {
            lock (_sync)
            {
                return _flags.HasValue;
            }
        }
    }

    public bool TryGetKittyKeyboardQueryResult(out int? flags)
    {
        TaskCompletionSource<int?>? request;
        lock (_sync)
        {
            request = _kittyKeyboardQuery;
        }

        if (request is null || !request.Task.IsCompletedSuccessfully)
        {
            flags = null;
            return false;
        }

        flags = request.Task.Result;
        return true;
    }

    public bool TryConsume(CsiToken token)
    {
        if (TryConsumeKittyKeyboardQueryReply(token))
        {
            return true;
        }

        if (TryConsumeKittyKeyboardQuerySentinel(token))
        {
            return true;
        }

        return false;
    }

    private bool TryConsumeKittyKeyboardQueryReply(CsiToken token)
    {
        if (token.Final != 'u' || token.PrivateMarker != '?' || token.Intermediates.Length != 0)
        {
            return false;
        }

        lock (_sync)
        {
            // A positive keyboard reply can arrive after the startup deadline.
            // It still belongs to the original query until that query's DA1.
            if (_awaitingDa1 && token.Parameters.Length == 1 && VtInputDecoder.HasReportParameters(token))
            {
                _flags = token.Parameters[0];
            }
        }
        return true;
    }

    private bool TryConsumeKittyKeyboardQuerySentinel(CsiToken token)
    {
        if (token.Final != 'c' || token.PrivateMarker != '?' || token.Intermediates.Length != 0)
        {
            return false;
        }

        lock (_sync)
        {
            if (!_awaitingDa1 || !VtInputDecoder.HasReportParameters(token))
            {
                return false;
            }

            // DA1 is untagged. Drain it even if the keyboard probe has already timed out.
            _awaitingDa1 = false;
            _kittyKeyboardQuery?.TrySetResult(_flags);
            return true;
        }
    }
}
