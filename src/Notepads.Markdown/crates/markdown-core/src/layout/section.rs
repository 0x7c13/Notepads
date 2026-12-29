// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE file in the project root for license information.
// ---------------------------------------------------------------------------------------------

use super::storage::LayoutRows;
use crate::error::CoreError;
use crate::ir::{NodeId, NodeKind, NodeRow};
use crate::model::AcceptedModel;
use crate::outline::heading_level;
use crate::policy::Operation;

const EXCLUDED: u8 = 0;
const ANCESTOR: u8 = 1;
const BODY: u8 = 2;

pub(super) struct Section {
    pub(super) heading: NodeId,
    members: LayoutRows<u8>,
}

impl Section {
    pub(super) fn new(
        model: &AcceptedModel,
        first: NodeId,
        op: &mut Operation,
    ) -> Result<Self, CoreError> {
        let nodes = model.ir().nodes();
        let row = |node: NodeId, op: &mut Operation| -> Result<NodeRow, CoreError> {
            op.events(1)?;
            op.scan(size_of::<NodeRow>() as u64)?;
            nodes
                .get(node.index())
                .copied()
                .ok_or_else(|| op.fail(CoreError::UnknownId))
        };
        let start = row(first, op)?;
        if start.flow != model.main_flow_id() || start.kind != NodeKind::Heading {
            return Err(op.fail(CoreError::UnknownId));
        }
        let level = heading_level(model, start, op)?;
        let mut members = LayoutRows::new(nodes.len(), op)?;
        for _ in 0..nodes.len() {
            members.push(EXCLUDED, op)?;
        }
        let mut ancestor = start.parent;
        while let Some(node) = ancestor {
            op.copy(1)?;
            members.values[node.index()] = ANCESTOR;
            ancestor = row(node, op)?.parent;
        }
        let mut current = first;
        loop {
            // The accepted main tree is already in outline order. Stop while
            // marking members, without generating labels or fragment targets.
            let current_row = row(current, op)?;
            if current != first
                && current_row.kind == NodeKind::Heading
                && heading_level(model, current_row, op)? <= level
            {
                // Containers entered solely to reach the stopping heading have no excerpt content.
                while let Some(parent) = row(current, op)?.parent {
                    if members.values[parent.index()] != BODY
                        || row(parent, op)?.first_child != Some(current)
                    {
                        break;
                    }
                    op.copy(1)?;
                    members.values[parent.index()] = EXCLUDED;
                    current = parent;
                }
                break;
            }
            op.copy(1)?;
            members.values[current.index()] = BODY;
            if let Some(child) = current_row.first_child {
                current = child;
                continue;
            }
            loop {
                let current_row = row(current, op)?;
                if let Some(next) = current_row.next_sibling {
                    current = next;
                    break;
                }
                let Some(parent) = current_row.parent else {
                    return Ok(Self {
                        heading: first,
                        members,
                    });
                };
                current = parent;
            }
        }
        Ok(Self {
            heading: first,
            members,
        })
    }

    pub(super) fn contains(&self, node: NodeId, op: &mut Operation) -> Result<bool, CoreError> {
        Ok(self.membership(node, op)? != EXCLUDED)
    }

    pub(super) fn contains_body(
        &self,
        node: NodeId,
        op: &mut Operation,
    ) -> Result<bool, CoreError> {
        Ok(self.membership(node, op)? == BODY)
    }

    fn membership(&self, node: NodeId, op: &mut Operation) -> Result<u8, CoreError> {
        op.scan(1)?;
        self.members
            .values
            .get(node.index())
            .copied()
            .ok_or_else(|| op.fail(CoreError::UnknownId))
    }
}
