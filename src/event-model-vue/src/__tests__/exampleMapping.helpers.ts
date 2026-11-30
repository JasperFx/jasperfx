import type { EventModelGraph } from '../layout'

export type { EventModelDescriptor } from '../types'

/** Every coordinate a layout decides, without the descriptors it was decided from. */
export interface EventModelGraphSnapshot {
  nodes: unknown[]
  edges: unknown[]
  links: unknown[]
  lanes: unknown[]
  slices: unknown[]
  chapters: unknown[]
  chapterBandHeight: number
  examplesHeight: number
  width: number
  height: number
}

/**
 * The geometry of a laid-out model: every node, edge, link, lane, slice column and band with its
 * coordinates, and the descriptor objects dropped. What "coordinate-identical" compares, so that a model
 * carrying new members it does not use can be held against the same model without them.
 */
export function geometryOf(graph: EventModelGraph): EventModelGraphSnapshot {
  return {
    nodes: graph.nodes.map(({ element, ...rest }) => ({ ...rest, elementId: element.id })),
    edges: graph.edges,
    links: graph.links,
    lanes: graph.lanes,
    slices: graph.slices.map(({ descriptor, ...rest }) => ({ ...rest, name: descriptor.name })),
    chapters: graph.chapters,
    chapterBandHeight: graph.chapterBandHeight,
    examplesHeight: graph.examplesHeight,
    width: graph.width,
    height: graph.height
  }
}
