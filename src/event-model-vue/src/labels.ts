import type { EventModelDescriptor, EventModelSliceDescriptor, TypeDescriptor } from './types'

/**
 * Event Model labels: the text a model shows for a type, a field or a slice in the domain's own language,
 * while the code is written in another (`[EventModelLabel]` in JasperFx). The producer sends them, one label
 * per type across the whole model; this package shows the label wherever it shows a name.
 *
 * Display only. Slices, elements, trails, mappings, filters and links are still keyed and joined by names,
 * and hotspot texts stay as the producer wrote them, in code names: they are findings for the developers.
 * Pure, like every other decision this package makes about a model.
 */

function hasText(value: string | null | undefined): value is string {
  return !!value && value.trim().length > 0
}

/** A type as a reader sees it: its label, else its short name. Empty for no type. */
export function typeLabel(type: TypeDescriptor | null | undefined): string {
  if (!type) return ''
  return hasText(type.label) ? type.label : type.name
}

/** Whether a type carries a label of its own. */
export function isLabelled(type: TypeDescriptor | null | undefined): boolean {
  return hasText(type?.label)
}

/** A slice as a reader sees it: its label, else its name. In the view, a host's `sliceLabel` comes first. */
export function sliceLabelOf(slice: EventModelSliceDescriptor): string {
  return hasText(slice.label) ? slice.label : slice.name
}

/**
 * A model's labels, looked up by the short names a specification body writes (`StudentEnrolled`,
 * `CourseId`). A short name that two types of the model share finds nothing: there is no telling which one
 * the body meant, and the code name is the honest fallback.
 */
export interface ModelLabels {
  /** The label of the model's one type with this short name, or undefined. */
  type(name: string): string | undefined
  /** The label of a field of the model's one type with this short name, or undefined. */
  field(typeName: string, fieldName: string): string | undefined
  /**
   * A value of a field of the model's one type with this short name, by the labels of its enum's members
   * (jasperfx#1369), or undefined when the field's type is no enum with labelled members, or the value names none
   * of them. A combination of flags, `Fire, Water`, shows each member by its label when every one of them has one.
   */
  value?(typeName: string, fieldName: string, value: string): string | undefined
}

/**
 * The labels of a model by short name. A type is identified as everywhere in this package: by its full name
 * when it carries an assembly, else by its name alone, which a declared type shares with the real one.
 */
export function labelsOf(descriptor: EventModelDescriptor | null | undefined): ModelLabels {
  const identities = new Map<string, Set<string>>()
  const typeLabels = new Map<string, string>()
  const fieldLabels = new Map<string, Map<string, string>>()
  // jasperfx#1369: an enum's member labels by its short name, and the short name of each field's type
  const memberLabels = new Map<string, Record<string, string>>()
  const fieldTypes = new Map<string, Map<string, string>>()

  const see = (type: TypeDescriptor | null | undefined) => {
    if (!type?.name) return

    const known = identities.get(type.name) ?? new Set<string>()
    if (type.assemblyName) known.add(type.fullName ?? type.name)
    identities.set(type.name, known)

    if (hasText(type.label) && !typeLabels.has(type.name)) typeLabels.set(type.name, type.label)
    if (type.memberLabels && !memberLabels.has(type.name)) memberLabels.set(type.name, type.memberLabels)
  }

  for (const slice of descriptor?.slices ?? []) {
    for (const element of slice.elements ?? []) see(element.type)
    for (const type of slice.aggregateTypes ?? []) see(type)
  }
  for (const aggregate of descriptor?.aggregates ?? []) {
    see(aggregate.type)
    for (const type of aggregate.appliedEvents ?? []) see(type)
  }
  for (const shape of descriptor?.shapes ?? []) {
    see(shape.type)
    const fields = fieldLabels.get(shape.type.name) ?? new Map<string, string>()
    const types = fieldTypes.get(shape.type.name) ?? new Map<string, string>()
    for (const field of shape.fields ?? []) {
      see(field.type)
      if (hasText(field.label) && !fields.has(field.name.toLowerCase())) fields.set(field.name.toLowerCase(), field.label)
      if (field.type?.name && !types.has(field.name.toLowerCase())) types.set(field.name.toLowerCase(), field.type.name)
    }
    fieldLabels.set(shape.type.name, fields)
    fieldTypes.set(shape.type.name, types)
  }

  const unique = (name: string) => (identities.get(name)?.size ?? 0) <= 1

  const memberLabel = (members: Record<string, string>, name: string): string | undefined =>
    Object.prototype.hasOwnProperty.call(members, name) && hasText(members[name]) ? members[name] : undefined

  return {
    type: (name) => (unique(name) ? typeLabels.get(name) : undefined),
    field: (typeName, fieldName) =>
      unique(typeName) ? fieldLabels.get(typeName)?.get(fieldName.toLowerCase()) : undefined,
    value: (typeName, fieldName, value) => {
      if (memberLabels.size === 0 || !unique(typeName)) return undefined
      const enumName = fieldTypes.get(typeName)?.get(fieldName.toLowerCase())
      if (!enumName || !unique(enumName)) return undefined
      const members = memberLabels.get(enumName)
      if (!members) return undefined

      const whole = memberLabel(members, value.trim())
      if (whole !== undefined || !value.includes(',')) return whole

      const parts = value.split(',').map((part) => memberLabel(members, part.trim()))
      return parts.every((part) => part !== undefined) ? parts.join(', ') : undefined
    }
  }
}
