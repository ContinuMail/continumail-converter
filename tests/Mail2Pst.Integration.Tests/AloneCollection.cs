// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
using Xunit;

namespace Mail2Pst.Integration.Tests;

/// <summary>
/// Tests that look at the whole process, so nothing else may run beside them. They count all memory that is allocated in it, or set
/// a value that the converter keeps for the process, or start a program through <c>Guard</c>, whose open file every program
/// that starts at the same moment would inherit and keep open.
/// </summary>
[CollectionDefinition("Alone", DisableParallelization = true)]
public sealed class AloneCollection { }
