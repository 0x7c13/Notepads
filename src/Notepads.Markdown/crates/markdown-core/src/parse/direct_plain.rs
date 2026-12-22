// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE file in the project root for license information.
// ---------------------------------------------------------------------------------------------

//! A restricted literal paragraph can be lowered in source order without
//! an AST, a hidden-owner search, or an atom permutation. The resulting
//! rows still go through normal independent validation and index building.

use super::*;

const SCAN_CHUNK: usize = 4096;

// Recognize a subset of Markdown, not a file format. In particular a JSON
// string may contain real Markdown. Reject uncertain syntax before reserving
// any rows. Scan the original bytes so that NUL is not mistaken for U+FFFD.
fn literal(text: &str, w: &mut OwnedWork<'_, '_>) -> Result<bool, CoreError> {
    let bytes = text.as_bytes();
    if !matches!(
        (bytes.first(), bytes.last()),
        (Some(b'['), Some(b']')) | (Some(b'{'), Some(b'}'))
    ) {
        return Ok(false);
    }
    let mut line_start = true;
    let mut after_bracket = false;
    let mut previous = 0;
    for (chunk, part) in bytes.chunks(SCAN_CHUNK).enumerate() {
        w.scan(part.len() as u64)?;
        for (offset, &byte) in part.iter().enumerate() {
            let next = bytes
                .get(chunk * SCAN_CHUNK + offset + 1)
                .copied()
                .unwrap_or(0);
            match byte {
                b'\n' if previous == b'\r' => (),
                b'\n' | b'\r' if !line_start && previous != b' ' => line_start = true,
                b' ' => (),
                _ => {
                    // Exclude TOC markers, wiki links and special labels.
                    if after_bracket && !matches!(byte, b'{' | b'"' | b'0'..=b'9' | b']') {
                        return Ok(false);
                    }
                    after_bracket = byte == b'[';
                    // No escapes, entities, links, delimiters or block starts.
                    // Allow decimals, negative numbers and intraword underscores.
                    let safe = match byte {
                        b'{' | b'}' | b'[' | b']' | b'"' | b',' => true,
                        b':' => previous == b'"',
                        b'-' => next.is_ascii_digit(),
                        b'.' => previous.is_ascii_digit() && next.is_ascii_digit(),
                        b'_' => previous.is_ascii_alphanumeric() && next.is_ascii_alphanumeric(),
                        _ => !byte.is_ascii() || byte.is_ascii_alphanumeric(),
                    };
                    if !safe {
                        return Ok(false);
                    }
                    line_start = false;
                }
            }
            previous = byte;
        }
    }
    Ok(true)
}

pub(super) fn try_build<'id>(
    input: &ParseInput,
    w: &mut OwnedWork<'id, '_>,
) -> Result<Option<CompactIr>, CoreError> {
    w.checkpoint_now()?;
    let source = input.source().text();
    let text = source
        .strip_suffix("\r\n")
        .or_else(|| source.strip_suffix(['\r', '\n']))
        .unwrap_or(source);
    if !literal(text, w)? {
        return Ok(None);
    }
    let limit = w.require_model_limits()?.depth;
    w.check_limit(LimitKind::Depth, 3, limit)?;
    let mut builder = b::DirectBuilder::new(w)?;
    let flow = builder.reserve_flow(w)?;
    let whole = SourceSpan::new(0, source.len() as u64)?;
    let domains = builder.source_parts(&[whole], w)?;
    let mut host = InlineHost {
        domains: builder.source_parts(&[whole], w)?,
        len: input.text().len() as u64,
        cursor: 0,
    };
    let seed = |kind, parent| b::DraftNodeSeed {
        parent,
        flow,
        kind,
        detail: None,
        initial: None,
    };
    let root = builder.reserve_node(seed(NodeKind::Document, None), w)?;
    let paragraph = builder.reserve_node(seed(NodeKind::Paragraph, Some(root)), w)?;
    let child = |kind| seed(kind, Some(paragraph));
    let first = builder.reserve_node(child(NodeKind::Text), w)?;
    let mut writer = builder.begin_target(w)?;
    let mut node = first;
    let mut start = 0;
    let mut cursor = 0;
    let mut charged_end = 0;
    while start < text.len() {
        let byte = text.as_bytes()[start];
        let soft = matches!(byte, b'\r' | b'\n');
        let crlf = byte == b'\r' && text.as_bytes().get(start + 1) == Some(&b'\n');
        let break_end = start + if crlf { 2 } else { 1 };
        let (end, width) = writer.with_read(|_, w| {
            let mut end = start;
            let mut units = 0;
            for c in text[start..].chars() {
                // Text and break spans visit the same input in order. Charge
                // bounded chunks once, including lookahead at span boundaries.
                if end + c.len_utf8() > charged_end {
                    let count = (text.len() - charged_end).min(SCAN_CHUNK);
                    w.scan(count as u64)?;
                    charged_end += count;
                }
                if soft {
                    if end >= break_end && c != ' ' {
                        break;
                    }
                    units = 1;
                } else if matches!(c, '\r' | '\n') {
                    break;
                } else {
                    units += c.len_utf16() as u64;
                }
                end += c.len_utf8();
            }
            Ok((end, units))
        })?;
        let span = SourceSpan::new(start as u64, end as u64)?;
        let target = TargetSpan {
            start: cursor,
            end: cursor + width,
        };
        let sibling = writer.with_rows(|b, w| {
            let next = if end == text.len() {
                None
            } else {
                let kind = if soft {
                    NodeKind::Text
                } else {
                    NodeKind::SoftBreak
                };
                Some(b.reserve_node(child(kind), w)?)
            };
            b.write_node(
                node,
                b::DraftNodeRow {
                    parent: Some(paragraph),
                    first_child: None,
                    next_sibling: next,
                    flow,
                    kind: if soft {
                        NodeKind::SoftBreak
                    } else {
                        NodeKind::Text
                    },
                    detail: None,
                    source_envelope: span,
                    logical: LogicalSpan::new(cursor, target.end)?,
                },
                w,
            )?;
            Ok(next)
        })?;
        if soft {
            let split = break_end as u64;
            let kind = if crlf {
                PrimitiveKind::CrLf
            } else if byte == b'\r' {
                PrimitiveKind::Cr
            } else {
                PrimitiveKind::Copy
            };
            emit(
                &mut writer,
                node,
                &mut host,
                SourceSpan::new(span.start(), split)?,
                target,
                Piece::Break(kind),
            )?;
            if split < span.end() {
                let hidden = TargetSpan {
                    start: target.end,
                    end: target.end,
                };
                emit(
                    &mut writer,
                    node,
                    &mut host,
                    SourceSpan::new(split, span.end())?,
                    hidden,
                    Piece::Indent,
                )?;
            }
        } else {
            emit(&mut writer, node, &mut host, span, target, Piece::Text)?;
        }
        cursor = target.end;
        start = end;
        if let Some(next) = sibling {
            node = next;
        }
    }
    if source.len() != text.len() {
        // A single final newline belongs to the paragraph, not a soft break.
        emit(
            &mut writer,
            paragraph,
            &mut host,
            SourceSpan::new(text.len() as u64, whole.end())?,
            TargetSpan {
                start: cursor,
                end: cursor,
            },
            Piece::Terminator,
        )?;
    }
    if host.cursor != host.len {
        return Err(writer.fail(CoreError::InvalidProvenance));
    }
    let atoms = writer.close_in_order()?;
    for (node, kind, parent, first_child) in [
        (root, NodeKind::Document, None, paragraph),
        (paragraph, NodeKind::Paragraph, Some(root), first),
    ] {
        builder.write_node(
            node,
            b::DraftNodeRow {
                parent,
                first_child: Some(first_child),
                next_sibling: None,
                flow,
                kind,
                detail: None,
                source_envelope: whole,
                logical: LogicalSpan::new(0, cursor)?,
            },
            w,
        )?;
    }
    builder.write_flow(
        flow,
        b::DraftFlowRow {
            scope: b::DraftFlowScope::Main,
            root,
            domains,
            atoms: atoms.into(),
            logical_utf16: cursor,
        },
        w,
    )?;
    builder.complete_nodes(w)?;
    w.checkpoint_now()?;
    builder.finish(w).map(Some)
}

// Claims use normalized UTF-8 offsets. The node envelopes, atom sources and
// primitive proofs retain the original offsets, including both bytes of CRLF.
struct InlineHost {
    domains: b::SourceBlockRef,
    len: u64,
    cursor: u64,
}

enum Piece {
    Text,
    Break(PrimitiveKind),
    Indent,
    Terminator,
}

fn emit(
    writer: &mut b::TargetWriter<'_, '_, '_, '_>,
    owner: b::NodeRef,
    host: &mut InlineHost,
    source: SourceSpan,
    target: TargetSpan,
    piece: Piece,
) -> Result<(), CoreError> {
    let width = match piece {
        Piece::Break(_) | Piece::Terminator => 1,
        Piece::Text | Piece::Indent => source.end() - source.start(),
    };
    let consumed = LocalUtf8Span::new(host.cursor, host.cursor + width)?;
    let ticket = writer.reserve_next()?;
    let born = ticket.born();
    let row = writer.with_rows(|b, w| {
        let (kind, claim, content, proof) = if let Piece::Break(kind) = piece {
            let value = b.text(" ", w)?;
            let primitives = b.primitive_parts(&[PrimitiveRow { source, kind }], w)?;
            let stages = b.stage_parts(
                &[b::DraftStageRow {
                    kind: StageKind::SoftBreakToSpace,
                    input: LocalUtf8Span::new(0, 1)?,
                    output: value,
                    parameter: 0,
                    accepted_by: born.primary(),
                }],
                w,
            )?;
            let proof = b.reserve_proof(w)?;
            b.write_proof(
                proof,
                b::DraftProofRow {
                    atom: born.into(),
                    primitives,
                    stages,
                    value,
                },
                w,
            )?;
            (
                AtomKind::Transform,
                ClaimKind::Break,
                b::DraftAtomContent::Pool(value),
                Some(proof),
            )
        } else {
            let kind = if matches!(piece, Piece::Text) {
                AtomKind::Copy
            } else {
                AtomKind::Hidden
            };
            let claim = if matches!(piece, Piece::Indent) {
                ClaimKind::Whitespace
            } else {
                ClaimKind::Block
            };
            (kind, claim, b::DraftAtomContent::Empty, None)
        };
        Ok(b::DraftOwnedAtom {
            owner,
            kind,
            target,
            sources: b.source_parts(&[source], w)?,
            proof,
            content,
            primary: b::DraftPrimaryAuthority {
                phase: NativePhase::Inline,
                kind: claim,
                consumed,
                host_role: HostRole::Inline,
                host_utf8_len: host.len,
                host_domains: host.domains,
            },
        })
    })?;
    writer.commit_owned(ticket, row)?;
    host.cursor = consumed.end();
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::identity::SourceKey;
    use crate::policy::{CancellationToken, SourceBudget, construction_scope};
    use crate::source::SourceDocument;

    #[test]
    fn literal_rows_match_full_grammar_including_ownership_and_break_proofs() {
        for text in [
            "[\n  {\n    \"user_id\": -3.14,\n    \"name\": \"李😀\"\n  },\n  {}\n]",
            "[\r  {\r    \"tags\": [\"a\", \"b\"],\r    \"enabled\": true\r  }\r]",
            "{\"data\": [1, 2, 3], \"name\": \"example\"}",
            "[\"A\", \"B\"]",
            "[1,\n  2,\n  3]",
            "[1, 2, 3]\r",
            "[\n  {}\n]\n",
            "[\r\n  {}\r\n]",
            "[\r\n    {\r\n        \"name\": \"示例😀\"\r\n    }\r\n]\r\n",
            "[\n  {},\r\n  {}\r]\r\n",
            "[\r  {\"name\": \"x\"}\r]\r",
            "[\n    {\n        \"n\": null\n    }\n]",
            &format!("[\"{}😀李\"]", "a".repeat(SCAN_CHUNK - 3)),
            &format!("[\"{}\",\r\n  1]", "a".repeat(SCAN_CHUNK - 5)),
            &format!(
                "[\r{}\r]",
                "{\"id\": 123, \"city\": \"杭州\"},".repeat(1024) + "{}"
            ),
        ] {
            let budget = SourceBudget::task_fixture();
            let mut op = budget.begin(CancellationToken::new());
            let doc = SourceDocument::new(
                SourceKey::new([55; 16], 1).unwrap(),
                text.as_bytes(),
                &mut op,
            )
            .unwrap();
            let input = ParseInput::prepare(doc.snapshot(), &mut op).unwrap();
            let config = ParseConfig::with_extensions(Profile::G3, Extensions::ALL);
            let (fast, full) = construction_scope(&mut op, |mut w| {
                let fast = try_build(&input, &mut w)?.expect("expected literal paragraph");
                let full = build_with_projection(&input, config, None, &mut w)?;
                w.finish()?;
                Ok::<_, CoreError>((fast, full))
            })
            .unwrap();
            assert!(fast.nodes().iter().eq(full.nodes().iter()), "{text}");
            assert!(fast.flows().iter().eq(full.flows().iter()));
            assert!(fast.proofs().iter().eq(full.proofs().iter()));
            assert!(fast.primitives().iter().eq(full.primitives().iter()));
            assert!(fast.stages().iter().eq(full.stages().iter()));
            assert_eq!(fast.atoms_len(), full.atoms_len());
            for i in 0..fast.atoms_len() {
                let mut a = fast.atom_at(i, &mut op).unwrap();
                let b = full.atom_at(i, &mut op).unwrap();
                let mut claim = fast.authority(a.claim, &mut op).unwrap();
                let expected = full.authority(b.claim, &mut op).unwrap();
                // The grammar appends hidden spans after all visible spans.
                assert!(
                    a.sources.slice(fast.sources()).unwrap().iter().eq(b
                        .sources
                        .slice(full.sources())
                        .unwrap()
                        .iter())
                );
                assert_eq!(claim.sources, a.sources);
                a.sources = b.sources;
                claim.sources = b.sources;
                assert_eq!(a, b);
                assert_eq!(claim, expected);
            }
        }
    }

    #[test]
    fn uncertain_markdown_uses_full_grammar() {
        let budget = SourceBudget::task_fixture();
        let mut op = budget.begin(CancellationToken::new());
        construction_scope(&mut op, |mut w| {
            for text in [
                "[toc]",
                "[[wiki]]",
                "[a]: x\n[a]",
                "[\"[1](url)\"]",
                "[\"**bold**\"]",
                "[\"_a_\"]",
                "[\"a  \nb\"]",
                "[\"a\n\nb\"]",
                "[\"&amp;\"]",
                "[\"<br>\"]",
                "[\"\\*\"]",
                "[\"https://example.com\"]",
                "[\"a@b.org\"]",
                "[\"\x60code\x60\"]",
                "[\":wave:\"]",
                "[\"$x$\"]",
                "[\n  - list\n]",
                "[\n  1. list\n]",
                "[\r\n\r\n  {}\r\n]",
                "[\r\n  {}\r\n]\r\n\r\n",
                "[\n\t{}\n]",
                "[\"a\0b\"]",
                "[\n# Heading\n]",
                "[\n  {}\n]\n\n",
            ] {
                assert!(!literal(text, &mut w)?, "{text:?}");
            }
            w.finish()
        })
        .unwrap();
    }
}
