output "cloudfront_domain" { value = aws_cloudfront_distribution.edge.domain_name }
output "cloudfront_distribution_id" { value = aws_cloudfront_distribution.edge.id }
output "dynamodb_table" { value = aws_dynamodb_table.mappings.name }
output "arc_routing_controls" { value = { for k, v in aws_route53recoverycontrolconfig_routing_control.write_primary : k => v.arn } }
output "arc_cluster_endpoints" { value = aws_route53recoverycontrolconfig_cluster.arc.cluster_endpoints }
output "regional_albs" { value = { for k, m in local.regions : k => m.alb_dns_name } }
