// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using Xunit;

namespace CtrlZ.App.Tests;

/// <summary>
/// Tests that point CTRLZ_DATA_DIR at a temporary folder. The variable belongs to the whole process,
/// so they must never run next to each other or next to a test that reads it.
/// </summary>
[CollectionDefinition(nameof(DataFolderCollection), DisableParallelization = true)]
public sealed class DataFolderCollection;
