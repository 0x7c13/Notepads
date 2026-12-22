// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE file in the project root for license information.
// ---------------------------------------------------------------------------------------------
#pragma once
#include <cmath>
#include <limits>

namespace Notepads::Markdown::Native
{
    inline double PrintEndInChild(double end, double childOrigin) noexcept
    {
        // A child cut projected into the parent can round down on addition.
        // Advance one representable parent coordinate before subtracting so
        // a round trip cannot turn that cut into the middle of the prior line.
        return std::nextafter(end, std::numeric_limits<double>::infinity()) - childOrigin;
    }
}
