variable "name" {
  type = string
}
variable "parent_id" {
  type = string
}
variable "location" {
  type     = string
  nullable = true
}
variable "source_root" {
  type = string
}
variable "artifact_dir" {
  type = string
}
variable "entry_point" {
  type = string
}
variable "template_schema" {
  type = string
}
variable "parameters" {
  type      = any
  sensitive = true
}
variable "output_names" {
  type = set(string)
}
